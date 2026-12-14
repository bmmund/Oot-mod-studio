namespace OotModStudio.Mods;

public enum TargetLayout { Eden, Ryujinx, Custom }

/// A place mods get installed. Path is the per-game mod folder; each mod lands in &lt;Path&gt;/&lt;ModName&gt;/romfs.
public sealed class DeployTarget
{
    public const string TitleId = "0400486024DEC000";

    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public TargetLayout Layout { get; set; }
    public bool Enabled { get; set; } = true;

    /// Per-game mod folder from an emulator's user folder (e.g. %APPDATA%\eden).
    public static string GameFolderFor(TargetLayout layout, string emulatorRoot) => layout switch
    {
        TargetLayout.Eden => System.IO.Path.Combine(emulatorRoot, "load", TitleId),
        TargetLayout.Ryujinx => System.IO.Path.Combine(emulatorRoot, "mods", "contents", TitleId),
        _ => emulatorRoot,
    };

    /// Added by the startup look for emulators and recomps (TargetAutoscan), switched off, and not switched by the
    /// user since: the user switches on the ones they want. An auto-added recomp target follows its recomp's newer
    /// build. Cleared when the user flips its switch (<see cref="SwitchByUser"/>): it is then the user's target, which
    /// the look never moves (SCAN-B2: one switched on and off again used to be moved).
    public bool AutoAdded { get; set; }

    /// The user switched this target on or off: it is theirs from now on (<see cref="AutoAdded"/> cleared).
    public void SwitchByUser(bool on)
    {
        Enabled = on;
        AutoAdded = false;
    }

    /// A Switch emulator the studio installs into. <paramref name="Folder"/>: its user folder's name in %APPDATA%;
    /// <paramref name="Exes"/>: its program, for a portable copy (user\ beside a yuzu-family exe, portable\ beside
    /// Ryujinx's); <paramref name="Signs"/>: a sub-folder one of which a real user folder has (an empty folder left
    /// behind isn't an install). The yuzu family (yuzu, suyu, Citron, sudachi, Torzu) loads mods the way Eden does.
    public sealed record Emulator(string Name, string Folder, TargetLayout Layout, string[] Processes, string[] Exes, string[] Signs);

    public static readonly Emulator[] KnownEmulators =
    [
        new("Lichii", "lichii", TargetLayout.Eden, ["lichii", "lichii-cli"], ["lichii.exe"], []),
        new("Eden", "eden", TargetLayout.Eden, ["eden", "eden-cli"], ["eden.exe"], []),
        new("Ryujinx", "Ryujinx", TargetLayout.Ryujinx, ["Ryujinx", "Ryujinx.Ava"], ["Ryujinx.exe", "Ryujinx.Ava.exe"], []),
        new("yuzu", "yuzu", TargetLayout.Eden, ["yuzu", "yuzu-cmd"], ["yuzu.exe"], ["load", "nand", "config"]),
        new("suyu", "suyu", TargetLayout.Eden, ["suyu", "suyu-cmd"], ["suyu.exe"], ["load", "nand", "config"]),
        new("Citron", "citron", TargetLayout.Eden, ["citron", "citron-cmd"], ["citron.exe"], ["load", "nand", "config"]),
        new("sudachi", "sudachi", TargetLayout.Eden, ["sudachi", "sudachi-cmd"], ["sudachi.exe"], ["load", "nand", "config"]),
        new("Torzu", "torzu", TargetLayout.Eden, ["torzu", "torzu-cmd"], ["torzu.exe"], ["load", "nand", "config"]),
    ];

    /// The Switch emulators whose user folder is in %APPDATA% (or <paramref name="appData"/>; on macOS and Linux, the
    /// standard Application Support, XDG and Flatpak locations), by name: Lichii first (it loads mods the way Eden
    /// does: load\&lt;title id&gt;), then Eden, Ryujinx and the yuzu family. Only folder checks: it runs every few
    /// seconds for the Setup checklist.
    public static List<DeployTarget> Detect(string? appData = null)
    {
        var found = new List<DeployTarget>();
        if (appData != null || OperatingSystem.IsWindows())
        {
            string baseDir = appData ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            foreach (var e in KnownEmulators)
            {
                var root = System.IO.Path.Combine(baseDir, e.Folder);
                if (!IsEmulatorRoot(e, root)) continue;
                found.Add(new DeployTarget { Name = e.Name, Layout = e.Layout, Path = GameFolderFor(e.Layout, root) });
            }
            return found;
        }
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var e in KnownEmulators)
        {
            foreach (var (root, requireData) in UnixRoots(e))
            {
                if (!Directory.Exists(root)) continue;
                if (requireData ? !HasDataDir(e, root) : !IsEmulatorRoot(e, root)) continue;
                string full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(root));
                if (!seen.Add(full)) continue;
                found.Add(new DeployTarget { Name = e.Name, Layout = e.Layout, Path = GameFolderFor(e.Layout, root) });
            }
        }
        return found;
    }

    static bool IsEmulatorRoot(Emulator e, string root) =>
        Directory.Exists(root) && (e.Signs.Length == 0 || e.Signs.Any(s => Directory.Exists(System.IO.Path.Combine(root, s))));

    /// Guards Linux ~/.config/&lt;emu&gt; for yuzu-family emulators, which put Qt INI files there and their real data
    /// (load/, nand/) under ~/.local/share/&lt;emu&gt;.
    static bool HasDataDir(Emulator e, string root) =>
        Directory.Exists(root) && (e.Layout == TargetLayout.Ryujinx
            ? Directory.Exists(System.IO.Path.Combine(root, "mods")) || Directory.Exists(System.IO.Path.Combine(root, "bis"))
            : Directory.Exists(System.IO.Path.Combine(root, "load")) || Directory.Exists(System.IO.Path.Combine(root, "nand")));

    static IEnumerable<(string Root, bool RequireData)> UnixRoots(Emulator e)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) yield break;
        if (OperatingSystem.IsMacOS())
        {
            yield return (System.IO.Path.Combine(home, "Library", "Application Support", e.Folder), false);
            yield return (System.IO.Path.Combine(home, ".local", "share", e.Folder), false);
            yield break;
        }
        string? xdgData = RootedEnv("XDG_DATA_HOME");
        string? xdgConfig = RootedEnv("XDG_CONFIG_HOME");
        string defaultData = System.IO.Path.Combine(home, ".local", "share");
        string defaultConfig = System.IO.Path.Combine(home, ".config");
        if (e.Layout == TargetLayout.Ryujinx)
        {
            if (xdgConfig != null) yield return (System.IO.Path.Combine(xdgConfig, e.Folder), false);
            yield return (System.IO.Path.Combine(defaultConfig, e.Folder), false);
            if (xdgData != null) yield return (System.IO.Path.Combine(xdgData, e.Folder), false);
            yield return (System.IO.Path.Combine(defaultData, e.Folder), false);
            foreach (var app in FlatpakIds(e.Folder))
            {
                yield return (System.IO.Path.Combine(home, ".var", "app", app, "config", e.Folder), false);
                yield return (System.IO.Path.Combine(home, ".var", "app", app, "data", e.Folder), false);
            }
        }
        else
        {
            if (xdgData != null) yield return (System.IO.Path.Combine(xdgData, e.Folder), false);
            yield return (System.IO.Path.Combine(defaultData, e.Folder), false);
            foreach (var app in FlatpakIds(e.Folder))
                yield return (System.IO.Path.Combine(home, ".var", "app", app, "data", e.Folder), false);
            if (xdgConfig != null) yield return (System.IO.Path.Combine(xdgConfig, e.Folder), true);
            yield return (System.IO.Path.Combine(defaultConfig, e.Folder), true);
        }
    }

    static string? RootedEnv(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v && System.IO.Path.IsPathRooted(v) ? v : null;

    static string[] FlatpakIds(string folder) => folder switch
    {
        "Ryujinx" => ["org.ryujinx.Ryujinx", "io.github.ryubing.Ryujinx"],
        "eden" => ["dev.eden_emu.eden", "io.github.eden_emu.Eden"],
        "yuzu" => ["org.yuzu_emu.yuzu"],
        "suyu" => ["dev.suyu_emu.suyu"],
        "citron" => ["org.citron_emu.citron"],
        "sudachi" => ["org.sudachi_emu.sudachi"],
        "torzu" => ["org.torzu_emu.torzu"],
        "lichii" => ["org.lichii_emu.lichii"],
        _ => [],
    };

    /// The portable copy of a Switch emulator in <paramref name="exeFolder"/> (its exe there, its user folder beside
    /// it: user\ for the yuzu family, portable\ for Ryujinx); null when there is none.
    public static DeployTarget? DetectPortable(string exeFolder)
    {
        foreach (var e in KnownEmulators)
        {
            var binaries = OperatingSystem.IsWindows() ? (IEnumerable<string>)e.Exes : e.Exes.Concat(e.Processes);
            if (!binaries.Any(x => File.Exists(System.IO.Path.Combine(exeFolder, x)))) continue;
            string user = System.IO.Path.Combine(exeFolder, e.Layout == TargetLayout.Ryujinx ? "portable" : "user");
            if (!Directory.Exists(user)) return null;
            return new DeployTarget { Name = e.Name + " (portable)", Layout = e.Layout, Path = GameFolderFor(e.Layout, user) };
        }
        return null;
    }

    /// The known emulator a target is a folder of (by its name); null for others.
    internal static Emulator? EmulatorOf(DeployTarget t) =>
        KnownEmulators.FirstOrDefault(e => t.Name.Contains(e.Name, StringComparison.OrdinalIgnoreCase) && e.Layout == t.Layout);

    /// The game's mod folder from a folder picked at any level: the emulator's user folder, its load (or
    /// mods\contents) folder, the title folder itself, or a mod inside it. A wrong pick used to install mods into
    /// a folder the emulator never reads (picking eden\load gave load\load\&lt;title id&gt;).
    public static string NormaliseGameFolder(TargetLayout layout, string picked)
    {
        string full = System.IO.Path.TrimEndingDirectorySeparator(picked);
        // inside the title folder (or the title folder itself): cut back to it
        var parts = full.Split(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        int title = Array.FindLastIndex(parts, p => p.Equals(TitleId, StringComparison.OrdinalIgnoreCase));
        if (title >= 0) return string.Join(System.IO.Path.DirectorySeparatorChar, parts[..(title + 1)]);
        string name = System.IO.Path.GetFileName(full), parent = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(full) ?? "");
        return layout switch
        {
            TargetLayout.Eden when name.Equals("load", StringComparison.OrdinalIgnoreCase) => System.IO.Path.Combine(full, TitleId),
            TargetLayout.Ryujinx when name.Equals("contents", StringComparison.OrdinalIgnoreCase) && parent.Equals("mods", StringComparison.OrdinalIgnoreCase) => System.IO.Path.Combine(full, TitleId),
            TargetLayout.Ryujinx when name.Equals("mods", StringComparison.OrdinalIgnoreCase) => System.IO.Path.Combine(full, "contents", TitleId),
            TargetLayout.Custom => full,
            _ => GameFolderFor(layout, full),
        };
    }

    /// Emulator processes that may hold the mod files open.
    [System.Text.Json.Serialization.JsonIgnore]
    public string[] ProcessNames => Layout switch
    {
        // Lichii loads mods the way Eden does, so it is an Eden-layout target told apart by its name
        // (the yuzu family too: each told apart by its name, Eden's when the name says none)
        TargetLayout.Eden => EmulatorOf(this)?.Processes ?? ["eden", "eden-cli"],
        TargetLayout.Ryujinx => ["Ryujinx", "Ryujinx.Ava"],
        // a recomp's mods folder (Ocarina Reborn): RecompTargets.cs
        _ => RecompTargets.ProcessesFor(this),
    };

    public override string ToString() => $"{Name} ({Layout}) -> {Path}";
}
