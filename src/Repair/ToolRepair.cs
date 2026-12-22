using Microsoft.Win32;
using OotModStudio.Mods;
using OotModStudio.Tools;
using OotModStudio.Workspace;

namespace OotModStudio.Repair;

/// The programs and data files the app runs or reads (Switch Toolbox, the RESTBL Calculator and its data, Blender,
/// 7-Zip, the game dump): each remembered where it last worked (<see cref="KnownGood"/>), found again when it moved, and
/// for the two required tools a copy of their libraries kept (last-good\), used while an updated build can't be.
/// Nothing is downloaded and no program's own file is changed here.
public static class ToolRepair
{
    /// How long a place that was searched for in vain isn't searched for again.
    static readonly TimeSpan SearchAgain = TimeSpan.FromDays(1);

    /// At start-up, before the tools are needed, and before a tool is run. A few looks at the disk when everything is
    /// where it was. Changed settings are saved. Returns whether a setting changed.
    public static bool Settle(StudioConfig cfg)
    {
        if (RepairPaths.Folder == null) return false;
        var before = RepairLog.Settings.ToDictionary(n => n, n => RepairLog.Setting(cfg, n));
        var (tb, rc) = RequiredTools.Check(cfg, CacheFolder);

        Tool("toolbox", "Switch Toolbox", "Models and textures are read and written with it.", cfg, before, nameof(StudioConfig.ToolboxExe), tb,
            () => RequiredTools.Check(cfg, CacheFolder).Toolbox,
            old => MovedFinder.FindFile(old, p => RequiredTools.CheckToolbox(p).Ready) is { } p ? [(nameof(StudioConfig.ToolboxExe), p)] : null,
            "Open Settings › Tool updates and press Update Switch Toolbox, or choose a Toolbox.exe that works under Game files.");
        Tool("calculator", "The RESTBL Calculator", "The game's size table is worked out with it.", cfg, before, nameof(StudioConfig.DataRoot), rc,
            () => RequiredTools.Check(cfg, CacheFolder).Calculator,
            old =>
            {
                string? set = before[nameof(StudioConfig.RestblTool)];
                string exe = set != null && set.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? set
                    : Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(old)) ?? old, RequiredTools.CalculatorExe);
                if (MovedFinder.FindFile(exe, p => DataBeside(p) != null && RequiredTools.CheckCalculator(p, CacheFolder).Ready) is not { } p) return null;
                return set == null ? [(nameof(StudioConfig.DataRoot), DataBeside(p)!)] : [(nameof(StudioConfig.DataRoot), DataBeside(p)!), (nameof(StudioConfig.RestblTool), p)];
            },
            "Open Settings › Tool updates and press Update RESTBL Calculator, or choose its Data folder under Game files.");

        Moved(cfg, "blender", nameof(StudioConfig.BlenderExe), "Blender", File.Exists, old => MovedFinder.FindFile(old, _ => true),
              p => new(p, KnownGood.VersionOf(p), KnownGood.StampOf(p)), "Importing .blend files uses it.", "Choose blender.exe in Settings › Updates and repairs.");
        Moved(cfg, "nup", nameof(StudioConfig.GameNup), "The game dump (.nup)", File.Exists,
              old => MovedFinder.FindFile(old, p => KnownGood.Get("nup") is not { Stamp: { } s } || s.Split('|')[0] == new FileInfo(p).Length.ToString()),
              p => new(p, null, KnownGood.StampOf(p)), "The game's original files are read from it.", "Choose it under Settings › Game files.");
        Moved(cfg, "romfs", nameof(StudioConfig.GameRomfs), "The game dump's romfs folder", Directory.Exists,
              old => MovedFinder.FindFolder(old, p => RomfsDump.At(p) is { } r && (KnownGood.Get("romfs") is not { Version: { } v } || v == r.VersionName)),
              p => new(p, RomfsDump.At(p)?.VersionName, null), "The game's original files are read from it.", "Choose it under Settings › Game files.");
        Library(cfg);

        bool changed = before.Any(kv => !PathsEqual.Same(kv.Value, RepairLog.Setting(cfg, kv.Key)));
        if (changed) cfg.Save();
        return changed;
    }

    /// Tests: the calculator's taken-out assemblies go into the test's own folder.
    static string? CacheFolder => RepairPaths.FolderForTests is { } t ? Path.Combine(t, "restbl") : null;

    static string? DataBeside(string exe) => RequiredTools.DataFolder(Path.Combine(Path.GetDirectoryName(exe)!, "Data"));

    /// One required tool: ready where it is, found again, or its kept libraries used meanwhile.
    static void Tool(string key, string name, string use, StudioConfig cfg, Dictionary<string, string?> before, string setting, ToolState now, Func<ToolState> check,
                     Func<string, List<(string Setting, string Value)>?> find, string doThis)
    {
        string? was = before[setting];
        bool gone = !string.IsNullOrWhiteSpace(was) && !File.Exists(was) && !Directory.Exists(was);
        if (gone && TargetAutoscan.Unplugged(was!))
        {
            RepairLog.Report(key, "drive|" + was, $"{name} is on a drive that isn't connected ({was}).", use, "Connect the drive and start the app again.");
            return;
        }
        // the user's own copy, moved, comes before another one the check found (beside the app, in its Tools folder)
        if (gone && Due(key, was!))
        {
            if (find(was!) is { } found && !RepairLog.WasUndone(key, was + ">" + found[0].Value))
            {
                foreach (var (s, v) in found) RepairLog.Set(cfg, s, v);
                now = check();
            }
            else Searched(key, was!);
        }
        if (now.Ready && now.Fallback == null)
        {
            // found again here, or by the check itself (a copy beside the app, or in its own Tools folder)
            string[] mine = key == "toolbox" ? [nameof(StudioConfig.ToolboxExe)] : [nameof(StudioConfig.DataRoot), nameof(StudioConfig.RestblTool)];
            var undo = mine.Where(s => !PathsEqual.Same(before[s], RepairLog.Setting(cfg, s))).Select(s => new RepairUndo("setting", s, before[s], RepairLog.Setting(cfg, s))).ToArray();
            if (gone && undo.Length > 0)
                RepairLog.Repaired(key, was + ">" + RepairLog.Setting(cfg, setting), $"{name} wasn't at {was} any more. The app uses the one at {now.Path} now.", undo);
            RepairLog.Solved(key);
        }
        else if (now.Fallback is { } why)
            RepairLog.Report(key, why, why, "The app uses the libraries it kept from the last version that worked, so your mods still build"
                             + (key == "toolbox" ? "; \"Edit in Switch Toolbox\" may not work." : "."), doThis);
        else if (!string.IsNullOrWhiteSpace(was))
            RepairLog.Report(key, now.Problem!, now.Problem!, use, doThis);
    }

    /// A single path setting: remembered while it is right, looked for when it is gone.
    static void Moved(StudioConfig cfg, string key, string setting, string name, Func<string, bool> there, Func<string, string?> find, Func<string, KnownGood.Item> remember,
                      string affects, string doThis)
    {
        string? was = RepairLog.Setting(cfg, setting);
        if (string.IsNullOrWhiteSpace(was)) { RepairLog.Solved(key); return; }
        if (there(was))
        {
            // the romfs' version is worked out only for a folder not seen before (it looks at a dozen files)
            if (KnownGood.Get(key) is not { } k || k.Path != was || k.Stamp != KnownGood.StampOf(was)) KnownGood.Set(key, remember(was));
            RepairLog.Solved(key);
            return;
        }
        if (TargetAutoscan.Unplugged(was))
        {
            RepairLog.Report(key, "drive|" + was, $"{name} is on a drive that isn't connected ({was}).", affects, "Connect the drive and start the app again.");
            return;
        }
        if (Due(key, was))
        {
            if (find(was) is { } found && !RepairLog.WasUndone(key, was + ">" + found))
            {
                RepairLog.Set(cfg, setting, found);
                RepairLog.Repaired(key, was + ">" + found, $"{name} wasn't at {was} any more. The app uses the one at {found} now.", new RepairUndo("setting", setting, was, found));
                return;
            }
            Searched(key, was);
        }
        RepairLog.Report(key, "gone|" + was, $"{name} isn't at {was} any more, and wasn't found nearby.", affects, doThis);
    }

    /// The mod library is only ever reported: the app writes there, so another folder is never guessed.
    static void Library(StudioConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.ModLibrary)) { RepairLog.Solved("library"); return; }
        if (LibraryGone(cfg))
        {
            KnownGood.Set("library", new(cfg.ModLibrary, "gone", null));
            RepairLog.Report("library", "gone|" + cfg.ModLibrary, $"Your mod library isn't at {cfg.ModLibrary} any more.", "Nothing is installed or changed until it is back.",
                             TargetAutoscan.Unplugged(cfg.ModLibrary) ? "Connect the drive and start the app again." : "Put the folder back, or choose where it is now under Settings › Mods.");
        }
        else if (Directory.Exists(cfg.ModLibrary)) { KnownGood.Set("library", new(cfg.ModLibrary, null, null)); RepairLog.Solved("library"); }
    }

    /// The library was there and has gone: an install now would take every mod out of the game.
    /// (The window makes the folder again when it opens, so an empty one still counts as gone.)
    public static bool LibraryGone(StudioConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.ModLibrary) || KnownGood.Get("library") is not { } known || known.Path != cfg.ModLibrary) return false;
        return !Directory.Exists(cfg.ModLibrary) || known.Version == "gone" && !Directory.EnumerateDirectories(cfg.ModLibrary).Any();
    }

    static bool Due(string key, string was) => KnownGood.Get("searched:" + key) is not { SearchedUtc: { } at } k || k.Path != was || DateTime.UtcNow - at > SearchAgain || DateTime.UtcNow < at;
    static void Searched(string key, string was) => KnownGood.Set("searched:" + key, new(was, null, null, DateTime.UtcNow));

    // ------------------------------------------------------------------ the kept libraries

    static string? LastGood(RequiredTool t) => RepairPaths.In(Path.Combine("last-good", t == RequiredTool.Toolbox ? "toolbox" : "calculator"));

    static string[] FilesOf(RequiredTool t) => t == RequiredTool.Toolbox ? [.. RequiredTools.ToolboxDlls, RequiredTools.SwizzleDll] : RequiredTools.CalculatorDlls;

    /// The kept libraries of a tool, when they are whole; null otherwise.
    internal static string? KeptLibraries(RequiredTool t) => LastGood(t) is { } d && FilesOf(t).All(f => File.Exists(Path.Combine(d, f))) ? d : null;

    /// Keeps a copy of a working tool's libraries, once per build. In the background.
    public static void Keep(ToolState tool)
    {
        if (!tool.Ready || tool.Fallback != null || tool.Folder is not { } from || LastGood(tool.Tool) is not { } to) return;
        string key = "libraries:" + tool.Tool;
        string? Source(string f) => f == RequiredTools.SwizzleDll ? RequiredTools.SwizzleIn(from) : Path.Combine(from, f);
        string stamp = string.Join(";", FilesOf(tool.Tool).Select(f => KnownGood.StampOf(Source(f))));
        if (KnownGood.Get(key)?.Stamp == stamp && KeptLibraries(tool.Tool) != null) return;
        string tmp = to + "." + Guid.NewGuid().ToString("N")[..8];
        try
        {
            Directory.CreateDirectory(tmp);
            foreach (var f in FilesOf(tool.Tool)) File.Copy(Source(f) ?? throw new FileNotFoundException(f), Path.Combine(tmp, f));
            if (Directory.Exists(to)) Directory.Delete(to, recursive: true);
            Directory.Move(tmp, to);
            KnownGood.Set(key, new(tool.Path ?? from, KnownGood.VersionOf(tool.Path), stamp));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        }
    }

    /// Both tools' libraries kept, and what old builds of the calculator left in its cache cleared. In the background.
    public static void KeepAll(StudioConfig cfg)
    {
        if (RepairPaths.Folder == null) return;
        var (tb, rc) = RequiredTools.Check(cfg, CacheFolder, use: false);
        Keep(tb); Keep(rc);
        if (rc.Ready && rc.Fallback == null && rc.Folder is { } used) DropOldCaches(used);
    }

    /// restbl\&lt;key&gt;: one folder per build of restbl.exe ever used. Those more than a month old and not in use go.
    static void DropOldCaches(string used)
    {
        if (RepairPaths.In("restbl") is not { } root || !Directory.Exists(root) || !PathsEqual.Same(Path.GetDirectoryName(used), root)) return;
        foreach (var d in new DirectoryInfo(root).EnumerateDirectories())
            if (!PathsEqual.Same(d.FullName, used) && d.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30))
                try { d.Delete(recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ 7-Zip

    static readonly AsyncLocal<IReadOnlyList<string>?> SevenZipTest = new();
    internal static IReadOnlyList<string>? SevenZipFoldersForTests { get => SevenZipTest.Value; set => SevenZipTest.Value = value; }

    /// 7z.exe: Program Files, where its installer says it is, or where it last worked (or near there).
    public static string? SevenZip()
    {
        var places = new List<string>();
        if (SevenZipFoldersForTests is { } given) places.AddRange(given);
        else
        {
            places.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip"));
            places.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip"));
            if (OperatingSystem.IsWindows())
                foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                    try
                    {
                        using var k = hive.OpenSubKey(@"Software\7-Zip");
                        foreach (var v in new[] { "Path64", "Path" }) if (k?.GetValue(v) is string { Length: > 0 } p) places.Add(p);
                    }
                    catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        string? exe = places.Select(p => Path.Combine(p, "7z.exe")).FirstOrDefault(File.Exists);
        if (exe == null && KnownGood.Get("7zip") is { } known) exe = File.Exists(known.Path) ? known.Path : MovedFinder.FindFile(known.Path, _ => true);
        if (exe != null) KnownGood.Set("7zip", new(exe, null, null));
        return exe;
    }
}
