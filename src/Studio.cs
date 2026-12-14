using OotModStudio.Models;
using OotModStudio.Mods;
using OotModStudio.Restbl;
using OotModStudio.Toolbox;
using OotModStudio.Workspace;
using RestblCalculator.Core;

namespace OotModStudio;

/// Wires the three original tools together around one mod:
///   NUP dump  ──(browse / extract)──▶ vanilla romfs ──(copy model)──▶ mod/romfs/Model
///   mod file ──(open)──▶ Switch Toolbox ──(save)──▶ recompress with game dictionary ──▶ rebuild RESTBL
public sealed class Studio : IDisposable
{
    public StudioConfig Config { get; }
    GameData? _game;
    ToolboxBridge? _toolbox;

    public event Action<string>? Log;
    /// Raised after a file Toolbox saved inside the mod has been processed.
    public event Action<string, RestblResult?>? ModFileUpdated;

    public Studio(StudioConfig config)
    {
        Config = config;
        Config.DataRoot = GameData.FindDataRoot(Config.DataRoot);
        Config.ToolboxExe = ToolboxBridge.Find(Config.ToolboxExe);
        // only a dump that is the one beside the app: with several, none is picked (the first one Windows listed was
        // a wrong one)
        // (and none when a romfs folder is set as the dump: a .nup would be read instead of it)
        if (GameFiles.Of(Config) == null && RomfsDump.Find(Config.GameRomfs, out _) is { } romfs) Config.GameRomfs = romfs.Folder;
        if (GameFiles.Of(Config) == null) Config.GameNup ??= SingleNup(AppContext.BaseDirectory);
        Config.ModLibrary ??= DefaultLibrary();
        // first run: every Switch emulator found by name (Lichii, Eden, Ryujinx, the yuzu family) is listed as a target,
        // switched OFF like everything the startup look finds (1.5.3): the Setup checklist and the
        // install pill then say to switch one on. The rest (recomps, portable copies, the other games' ports) is
        // found by that look once the window is idle (TargetAutoscan).
        // Never under tests: a test config with no targets picked up the real Lichii/Eden/Ryujinx folders and
        // its throwaway installs went there
        if (Config.Targets.Count == 0 && !Workspace.StudioConfig.RunningUnderTests) TargetAutoscan.AddSwitch(Config, DeployTarget.Detect());
    }

    /// The .nup in the nearest folder at or above <paramref name="start"/> that has any (up to 8 levels), when it is
    /// the only one there; null when there is none, or several (which one is the user's isn't known).
    internal static string? SingleNup(string start)
    {
        var dir = new DirectoryInfo(start);
        for (int i = 0; dir != null && i < 8; i++, dir = dir.Parent)
        {
            List<FileInfo> nups;
            try { nups = dir.EnumerateFiles("*.nup").Take(2).ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }
            if (nups.Count > 0) return nups.Count == 1 ? nups[0].FullName : null;
        }
        return null;
    }

    static string DefaultLibrary()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; dir != null && i < 8; i++, dir = dir.Parent)
        {
            try
            {
                if (dir.EnumerateFiles("*.nup").Any() || Directory.Exists(Path.Combine(dir.FullName, "SwitchToolbox")))
                    return Path.Combine(dir.FullName, "Mods");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OoT Mods");
    }

    // ------------------------------------------------------------------ mod manager
    ModLibrary? _library;
    readonly object _libraryLock = new();
    VanillaStore? _vanilla;
    bool _vanillaTried;

    /// The mod library. Before one is set (a prototype first run, until the checklist's "Use this"), the
    /// prototype's own library is read, without being written into the settings.
    /// The mod library. Read again when another program changed its library.json since (the command line, another
    /// window): the window used to keep the library it read at its start, so it installed, and saved back, mods
    /// switched on or off as they were then (a mod that was on was removed from the emulator, another never installed).
    public ModLibrary Library
    {
        get
        {
            // the window and an install ask at the same time: one of them reads it
            lock (_libraryLock)
            {
                var lib = _library ??= new ModLibrary(Config.ModLibrary ?? DefaultLibrary());
                if (lib.ChangedOnDisk) lib.Reload();
                return lib;
            }
        }
    }

    public void ResetLibrary() => _library = null;

    /// Vanilla files (base + update) from the .nup or the game romfs; null when neither is set.
    readonly object _lazyLock = new();

    public VanillaStore? Vanilla
    {
        get
        {
            // opened once, under a lock: a second thread used to see "tried" before the store was assigned and got null
            lock (_lazyLock)
            {
                if (!_vanillaTried)
                {
                    try
                    {
                        var files = GameFiles.Of(Config);
                        if (files != null) _vanilla = VanillaStore.Open(files.Romfs == null ? files.Path : null, files.Romfs?.Folder, files.Romfs?.Update);
                        else if (RomfsDump.At(Config.GameRomfs, out var why) == null && why != null) Say($"{Config.GameRomfs}: {why}");
                    }
                    catch (Exception e) { Say("Couldn't open vanilla files: " + e.Message); }
                    _vanillaTried = true;
                }
                return _vanilla;
            }
        }
    }

    public void ResetVanilla() { lock (_lazyLock) { _vanilla?.Dispose(); _vanilla = null; _vanillaTried = false; _dumpGeneration++; _game?.Dispose(); _game = null; } }   // the game data takes its dictionary from the dump

    int _dumpGeneration;

    /// Changes whenever the game dump may have changed (Settings pointed at another dump, or it was reopened).
    /// Caches held by one Studio key on it.
    public int DumpGeneration { get { lock (_lazyLock) return _dumpGeneration; } }

    /// Identifies the game dump itself, the same across Studio instances for the same files ("" with no dump).
    /// Caches shared between Studios (static ones) key on this; caches inside one Studio may use
    /// <see cref="DumpGeneration"/>. A cache never keeps a failed result under either key.
    public string DumpKey => Vanilla?.Key ?? "";

    /// Installs OoT's external BFRES string table (Shader/ExternalBinaryString.bfres.zs) for Syroot-based loading.
    public bool EnsureExternalStrings()
    {
        if (Preview.ResLoader.HasExternalStrings) return true;
        const string path = "Shader/ExternalBinaryString.bfres.zs";
        byte[]? raw = Vanilla?.Read(path);
        if (raw == null && Config.GameRomfs is { } r && File.Exists(Path.Combine(r, path))) raw = File.ReadAllBytes(Path.Combine(r, path));
        if (raw == null || !HasGame) return false;
        Preview.ResLoader.SetExternalStrings(Game.Decompress(raw, path));
        return true;
    }

    public byte[] ReadPlain(string file, string romfsPath)
    {
        var raw = File.ReadAllBytes(file);
        return raw.Length > 4 && raw[0] == 0x28 && raw[1] == 0xB5 ? Game.Decompress(raw, romfsPath) : raw;
    }

    public DeployPlan PlanDeploy() => Deployer.Plan(Library, HasGame ? Game : null, Vanilla);

    /// The plan for a list of mods taken earlier (the ones that are on, in load order): safe to work out in the
    /// background while the library is used by the window.
    public DeployPlan PlanDeploy(IReadOnlyList<LibraryMod> enabled) =>
        Deployer.ForLibrary(Deployer.Plan(enabled, HasGame ? Game : null, Vanilla, folder => Import.Anim.PlayedSets.For(this, folder)), Library);

    /// How many installs took the plan they were handed instead of planning again (tests and measurements).
    internal int PlansReused;

    readonly object _deployLock = new();
    volatile bool _installing;

    /// True while an install is writing into the emulator folders (from the window or after a Switch Toolbox save).
    public bool Installing => _installing;

    /// Raised after an install has run (on the thread that ran it): what is waiting to be installed has changed.
    public event Action? Installed;

    /// Installs the enabled mods into every enabled target and rebuilds the merged RESTBL. One install at a time: a
    /// Toolbox save and an Install click used to write the same folders and manifest together.
    /// <paramref name="forceSizeTable"/>: rebuild the size table even when nothing else changed (an Install click).
    public (DeployPlan Plan, List<DeployReport> Reports) DeployAll(bool forceSizeTable = false) => DeployAll(forceSizeTable, null);

    /// <paramref name="checkedPlan"/>: the plan the Install button just checked (INS-1). It is installed as it is when
    /// its <see cref="DeployPlan.InputKey"/> equals the key of the library on disk now (a fresh walk of every mod that
    /// is on, never the watched snapshot); anything changed since the check (a file, the load order, a mod switched,
    /// the text layer, the game) and the library is planned again.
    public (DeployPlan Plan, List<DeployReport> Reports) DeployAll(bool forceSizeTable, DeployPlan? checkedPlan)
    {
        // the read side of the write gate for the length of the install (WRITE-B1), whoever asked for it: the
        // window's job (it holds a lease already, so this one nests without waiting), a Switch Toolbox save, the
        // game-update dialog, the command line. It waits until no write session is open, so it is never called on
        // the window's thread. Taken before Installing is set: a writer that waits for "no install" before it
        // opens (the window's OpenModWriteAsync) must not wait for an install that is itself waiting for a write.
        // And taken before the install lock, not inside it: Dispose (the window closing, on its own thread) takes
        // that lock, and must not be stuck behind an install that waits for a write that never ends
        using var copying = Mods.ModWrites.GateFor(this).EnterInstall();
        lock (_deployLock)
        {
            _installing = true;
            try
            {
                // the library's folder has gone: an install now would take every mod out of the game
                if (Repair.ToolRepair.LibraryGone(Config))
                {
                    Say($"Nothing was installed: your mod library isn't at {Config.ModLibrary} any more. Put it back, or choose it again in Settings > Mods.");
                    return (new DeployPlan(), []);
                }
                var enabled = Library.Mods.Where(m => m.Enabled).ToList();
                // an emulator or recomp that moved since the last check is followed before anything is copied
                var on = Config.Targets.Where(t => t.Enabled).ToList();
                var emptied = Repair.TargetRepair.EmptiedNow(on);
                try
                {
                    var moved = Repair.TargetRepair.Check(on, enabled, RecompTargets.Cached ?? []);
                    if (Repair.TargetRepair.Apply(Config, moved)) foreach (var (t, _) in moved.Moves) Say($"{t.Name} was moved: your mods are installed into {t.Path} now.");
                    Repair.CodeModCheck.Check(enabled, Config);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Say("Couldn't check for emulator updates: " + e.Message); }
                var game0 = HasGame ? Game : null;
                DeployPlan plan;
                if (checkedPlan?.InputKey is { } had && ReferenceEquals(checkedPlan.Game, game0) && ReferenceEquals(checkedPlan.Vanilla, Vanilla)
                    && Deployer.InputKeyNow(enabled, Library, game0, Vanilla) == had)
                {
                    plan = checkedPlan;
                    Interlocked.Increment(ref PlansReused);
                }
                else plan = PlanDeploy(enabled);
                // with no target on, an install used to end without a word: the mods went nowhere
                if (!Config.Targets.Any(t => t.Enabled))
                {
                    Say("Nothing was installed: no emulator is set up to install to (or every one is switched off). Add yours in Settings > Mods > Emulator targets.");
                    return (plan, []);
                }
                // without the size-table data the install still copies the mods and leaves the table due (Deployer
                // says so in a warning). Version reads the game data, so it is asked only when there is some: asked
                // always, it threw "RESTBL Calculator data not found" and the whole install failed
                var game = HasGame ? Game : null;
                // the plan was made, or its key checked against a fresh walk, just now: its walk is the mods as they are
                var reports = Deployer.Deploy(plan, Config.Targets.ToList(), game, game != null ? Version : 0, new SyncProgress<string>(Say), forceSizeTable, planIsFresh: true);
                foreach (var r in reports)
                    Say($"{r.Target.Name}: {r.Copied} copied, {r.Unchanged} unchanged, {r.Removed} removed" + (r.Failed > 0 ? $", {r.Failed} couldn't be done (see the warnings)" : "") + (r.Restbl != null ? "; merged RESTBL written" : ""));
                Repair.TargetRepair.Remember(reports.Where(r => r.Failed == 0).Select(r => r.Target));
                Repair.TargetRepair.NoteRefilled(emptied.Where(t => reports.Any(r => r.Target == t && r.Failed == 0)));
                return (plan, reports);
            }
            finally
            {
                _installing = false;
                try { Installed?.Invoke(); } catch { }
            }
        }
    }

    public void Say(string s) => Log?.Invoke(s);

    public GameData Game
    {
        get
        {
            lock (_lazyLock)
            {
                if (_game != null) return _game;
                if (string.IsNullOrWhiteSpace(Config.DataRoot)) throw new InvalidOperationException(
                    "The RESTBL Calculator's Data folder wasn't found. The RESTBL Calculator is required: restart the app to download it, or set its Data folder in Settings.");
                // one dictionary rule for the whole app (Containers.ZsDictionaries): the dump's own pack first, else the data
                // folder's. Read here, under the lock, not lazily in the callback (that could deadlock against _lazyLock).
                byte[]? pack = null;
                try { pack = Vanilla?.Read(Containers.ZsDictionaries.RomfsPath); } catch (Exception e) { Say("Couldn't read the dump's ZsDic pack: " + e.Message); }
                return _game = new GameData(Config.DataRoot, Oot.OotId, GameData.DefaultExtraRoot, () => pack);
            }
        }
    }

    /// The game data can be read (the RESTBL Calculator's Data folder is set).
    public bool HasGame => !string.IsNullOrWhiteSpace(Config.DataRoot);

    /// The game version size tables are made for: the one set, else the romfs folder's own, else the newest known.
    public int Version => Config.Version is { } v && Game.Versions.Contains(v) ? v
        : GameFiles.Of(Config)?.Romfs is { } r && Game.Versions.Contains(r.Version) ? r.Version : Game.Latest;

    public ToolboxBridge Toolbox => _toolbox ??= CreateToolbox();

    ToolboxBridge CreateToolbox()
    {
        var t = new ToolboxBridge(Config.ToolboxExe ?? throw new InvalidOperationException("Switch Toolbox (Toolbox.exe) not found. Set it in Settings."));
        t.FileSaved += OnToolboxSaved;
        return t;
    }

    public ModWorkspace? Mod => string.IsNullOrEmpty(Config.ModRoot) ? null : new ModWorkspace(Config.ModRoot);

    public void ResetGame() { lock (_lazyLock) { _game?.Dispose(); _game = null; } }

    public void ResetToolbox() { _toolbox?.Dispose(); _toolbox = null; }

    /// Copies the entry into the mod (unless already there), then opens the mod's copy in Switch Toolbox.
    public string EditInToolbox(ModelEntry entry)
    {
        var mod = Mod ?? throw new InvalidOperationException("Choose the mod that should hold the edit (\"Edits go into\" in Models, or the mod picker in Workshop): edits are made to the mod's copy, never the original file.");
        string target = mod.PathFor(entry.RomfsPath);
        bool alreadyInMod = entry.DiskPath != null && PathsEqual.Same(entry.DiskPath, target);
        if (!alreadyInMod && !File.Exists(target))
        {
            mod.Add([entry]);
            Say($"Copied {entry.RomfsPath} into {mod.Romfs}");
        }
        OpenInToolbox(target);
        return target;
    }

    public void OpenInToolbox(string file)
    {
        // Snapshot the mod's copy before Toolbox can overwrite it, so the edit can be undone.
        if (Backups.Save(file) is { } b) Say($"Backed up {Path.GetFileName(file)} before editing ({Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(b))!)})");
        // Toolbox.exe was moved since it was set up: found again before it is started
        if (Config.ToolboxExe is { } exe && !File.Exists(exe) && Repair.ToolRepair.Settle(Config)) ResetToolbox();
        var tb = Toolbox;
        string? romfs = Config.GameRomfs;
        if (ToolboxBridge.ExternalStringTable(romfs) != null)
        {
            if (tb.SetGameRomfs(romfs!)) Say($"Pointed Switch Toolbox at {romfs} for the external BFRES string table");
        }
        else Say("Warning: no game romfs with Shader/ExternalBinaryString.bfres.zs is set. Toolbox will ask for it when it opens an OoT model.");
        if (Mod is { } mod && Directory.Exists(mod.Romfs)) tb.Watch(mod.Romfs);
        tb.Open(file);
        Say($"Opened {file} in Switch Toolbox");
    }

    readonly Dictionary<string, DateTime> _selfWrites = new(StringComparer.OrdinalIgnoreCase);
    readonly object _saveLock = new();

    void OnToolboxSaved(string path)
    {
        lock (_saveLock)
        try
        {
            var mod = Mod;
            if (mod == null || !Path.GetFullPath(path).StartsWith(mod.Romfs, StringComparison.OrdinalIgnoreCase)) return;
            // Our own recompression rewrites the file; don't treat that as another Toolbox save.
            if (_selfWrites.TryGetValue(path, out var t) && DateTime.UtcNow - t < TimeSpan.FromSeconds(10)) return;
            Say($"Toolbox saved {Path.GetRelativePath(mod.Romfs, path)}");
            RepairToolboxSave(path, mod);
            if (Config.AutoRecompress && path.EndsWith(".zs", StringComparison.OrdinalIgnoreCase))
                foreach (var (f, before, after) in mod.RecompressWithGameDictionary(Game))
                {
                    _selfWrites[mod.PathFor(f)] = DateTime.UtcNow;
                    Say($"  recompressed {f} with the game dictionary ({before:N0} -> {after:N0} bytes)");
                }
            // Keep each Toolbox save as a version too, so the next save never overwrites the only copy of it.
            Mods.Backups.Save(path);
            RestblResult? result = null;
            var libMod = Library.Mods.FirstOrDefault(m => PathsEqual.Same(m.Folder, mod.Root));
            if (libMod is { Enabled: true } && Config.AutoRestbl)
            {
                Say("  redeploying enabled mods (merged RESTBL)…");
                DeployAll();
            }
            else if (Config.AutoRestbl)
            {
                result = mod.BuildRestbl(Game, Config.Version, write: false);
                Say("  " + Describe(result));
            }
            ModFileUpdated?.Invoke(path, result);
        }
        catch (Exception e) { Say("  post-save processing failed: " + e.Message); }
    }

    /// Raised with (file, line) when a file Switch Toolbox saved into the mod was in its arrangement (repaired or not).
    public event Action<string, string>? ToolboxRepaired;

    /// Step one after a Toolbox save: the saved model repaired where it is (Mods.ToolboxRepair), before the
    /// recompress, size-table and redeploy steps. Internal so tests can run it without a Toolbox watcher.
    internal ToolboxRepair.Outcome RepairToolboxSave(string path, ModWorkspace mod)
    {
        var r = ToolboxRepair.RepairFile(path, ToolboxRepair.RomfsPathOf(path, mod.Romfs), this);
        if (r.Repaired) _selfWrites[path] = DateTime.UtcNow;   // our own write: not another Toolbox save
        if (r.Line != null) { Say("  " + r.Line); ToolboxRepaired?.Invoke(path, r.Line); }
        return r;
    }

    public static string Describe(RestblResult r)
    {
        int added = r.Entries.Count(e => e.Added), grown = r.Entries.Count(e => e.Grown), removed = r.Entries.Count(e => e.Removed);
        string head = $"RESTBL {GameData.VersionName(r.Version)}: {r.Modified} of {r.Files} files differ from vanilla; {added} added, {grown} grown, {removed} removed.";
        return r.Written != null ? head + " Wrote " + r.Written : r.Changed ? head + " Preview only." : head + " No table needed.";
    }

    /// Waits for an install that is running (a Switch Toolbox save can start one on its own thread): the game data
    /// it reads is not pulled from under it.
    public void Dispose()
    {
        _toolbox?.Dispose();   // first: no further saves arrive
        lock (_deployLock) { _game?.Dispose(); _vanilla?.Dispose(); }
    }
}
