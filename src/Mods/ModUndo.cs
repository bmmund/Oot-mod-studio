using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace OotModStudio.Mods;

/// A mod set aside by Delete or Clear, so Undo can put it back as it was.
/// <param name="Library">the library's root folder</param>
/// <param name="Name">the mod's folder name</param>
/// <param name="Folder">where the mod's folder was (and goes back to)</param>
/// <param name="Stash">its folder in &lt;library&gt;\.studio-trash (the whole mod, or for Clear everything but mod.json)</param>
/// <param name="Position">its place in the load order (0 = highest)</param>
/// <param name="WasWorking">it was the working mod (Undo makes it the working mod again)</param>
/// <param name="Cleared">Clear (the mod stayed, emptied) rather than Delete</param>
public sealed record StashedMod(string Library, string Name, string Folder, string Stash, int Position, bool Enabled, bool WasWorking, bool Cleared, DateTime When);

/// What <see cref="ModUndo.Stash"/> did: the stash, or why it couldn't (nothing was changed then).
public sealed record StashOutcome(StashedMod? Stash, string? Failure);

// OWNER: D
/// Delete and Clear without a confirm (UI-PROTOTYPE-SPEC.md section 3): the folder (for Clear, everything but
/// mod.json) is renamed into &lt;library&gt;\.studio-trash\&lt;name&gt;~&lt;ticks&gt; with its position, on/off state
/// and working mod recorded, so Undo can put it back; after 10 s it goes to the Recycle Bin, and a start-up sweep
/// clears leftovers. ModLibrary already skips dot-folders. A rename that fails (a file open elsewhere) changes
/// nothing and says why, so the caller can fall back to asking and the Recycle Bin.
public static class ModUndo
{
    /// The trash folder's name inside the library.
    public const string TrashFolder = ".studio-trash";

    /// How long Undo is offered.
    public static readonly TimeSpan UndoFor = TimeSpan.FromSeconds(10);

    public static string TrashOf(string libraryRoot) => Path.Combine(libraryRoot, TrashFolder);

    /// Sets <paramref name="mod"/> aside: the whole folder (Delete; the mod leaves the load order) or everything but
    /// mod.json (Clear; the mod stays where it is, empty, with an empty romfs to build into). Saves library.json.
    public static StashOutcome Stash(ModLibrary lib, LibraryMod mod, bool clear, string? workingModRoot)
    {
        int position = lib.Mods.FindIndex(m => m.Name.Equals(mod.Name, StringComparison.OrdinalIgnoreCase));
        if (position < 0) position = lib.Mods.Count;
        if (!Directory.Exists(mod.Folder)) return new(null, $"{mod.Name}'s folder isn't there any more.");
        string trash = TrashOf(lib.Root);
        string stash = Path.Combine(trash, $"{mod.Name}~{DateTime.UtcNow.Ticks}");
        bool working = ModFolders.Contains(mod.Folder, workingModRoot);
        try
        {
            Directory.CreateDirectory(trash);
            if (clear)
            {
                var entries = Directory.EnumerateFileSystemEntries(mod.Folder)
                    .Where(e => !Path.GetFileName(e).Equals("mod.json", StringComparison.OrdinalIgnoreCase)).ToList();
                Directory.CreateDirectory(stash);
                var moved = new List<(string From, string To)>();
                try
                {
                    foreach (var e in entries)
                    {
                        string to = Path.Combine(stash, Path.GetFileName(e));
                        if (Directory.Exists(e)) Directory.Move(e, to); else File.Move(e, to);
                        moved.Add((e, to));
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // put back what was moved: a half-cleared mod would be worse than none
                    foreach (var (from, to) in Enumerable.Reverse(moved))
                        try { if (Directory.Exists(to)) Directory.Move(to, from); else File.Move(to, from); } catch (Exception) { }
                    TryDeleteEmpty(stash);
                    TryDeleteEmpty(trash);
                    return new(null, WhyNot(mod, e));
                }
                Directory.CreateDirectory(mod.Romfs);
            }
            else
            {
                Directory.Move(mod.Folder, stash);
                lib.Mods.RemoveAll(m => m.Name.Equals(mod.Name, StringComparison.OrdinalIgnoreCase));
                lib.Save();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDeleteEmpty(trash);
            return new(null, WhyNot(mod, e));
        }
        return new(new StashedMod(lib.Root, mod.Name, mod.Folder, stash, position, mod.Enabled, working, clear, DateTime.UtcNow), null);
    }

    static string WhyNot(LibraryMod mod, Exception e) =>
        $"{mod.Name} couldn't be set aside for Undo ({e.Message.TrimEnd('.')}). A file in it is probably open in another program.";

    /// Puts a stashed mod back: its folder (or its files, after Clear), its place in the load order and its on/off
    /// state. Saves library.json. The caller makes it the working mod again when <see cref="StashedMod.WasWorking"/>.
    public static LibraryMod Restore(ModLibrary lib, StashedMod s) => Restore(lib, s, out _);

    /// <see cref="Restore(ModLibrary, StashedMod)"/>; <paramref name="keptOut"/> names what stayed in the trash after a
    /// Clear because the mod has a newer one of it (written during the Undo time), so the caller can say so.
    public static LibraryMod Restore(ModLibrary lib, StashedMod s, out List<string> keptOut)
    {
        keptOut = [];
        if (s.Cleared)
        {
            foreach (var e in Directory.EnumerateFileSystemEntries(s.Stash).ToList())
            {
                string to = Path.Combine(s.Folder, Path.GetFileName(e));
                if (Directory.Exists(e))
                {
                    // the empty romfs made by Clear gives way; anything written into the mod since is kept, and the
                    // stashed copy of that one folder stays in the trash (swept later)
                    TryDeleteEmpty(to);
                    if (!Directory.Exists(to)) Directory.Move(e, to); else keptOut.Add(Path.GetFileName(e));
                }
                else if (!File.Exists(to)) File.Move(e, to);
                else keptOut.Add(Path.GetFileName(e));
            }
            TryDeleteEmpty(s.Stash);
            TryDeleteEmpty(TrashOf(lib.Root));
            var existing = lib.Mods.FirstOrDefault(m => m.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;
        }
        else
        {
            if (Directory.Exists(s.Folder)) throw new IOException($"A mod called '{s.Name}' is in the library again, so the deleted one can't go back.");
            Directory.Move(s.Stash, s.Folder);
            TryDeleteEmpty(TrashOf(lib.Root));
        }
        ModInfo info = new() { Name = s.Name };
        string mj = Path.Combine(s.Folder, "mod.json");
        try { if (File.Exists(mj)) info = JsonSerializer.Deserialize<ModInfo>(File.ReadAllText(mj)) ?? info; } catch (JsonException) { }
        var mod = new LibraryMod { Folder = s.Folder, Info = info, Enabled = s.Enabled };
        lib.Mods.RemoveAll(m => m.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase));
        lib.Mods.Insert(Math.Clamp(s.Position, 0, lib.Mods.Count), mod);
        lib.Save();
        return mod;
    }

    /// The Undo time is up: the stash goes to the Recycle Bin (<paramref name="recycle"/>: how; tests pass their own).
    public static void Expire(StashedMod s, Action<string>? recycle = null)
    {
        if (Directory.Exists(s.Stash)) (recycle ?? RecycleFolder)(s.Stash);
        TryDeleteEmpty(TrashOf(s.Library));
    }

    /// <see cref="Expire"/> without holding up the window: the stash goes to the Recycle Bin on a worker thread (a
    /// big mod takes a while), then the empty trash folder is tidied on the caller's thread, so it never races a new
    /// Delete. Returns null when done, or why not (the stash then stays for the next start's sweep).
    public static async Task<string?> ExpireAsync(StashedMod s, Action<string>? recycle = null)
    {
        var how = recycle ?? RecycleFolder;
        string? failure = null;
        if (Directory.Exists(s.Stash))
        {
            failure = await Task.Run(() =>
            {
                try { how(s.Stash); return null; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { return e.Message; }
            });
        }
        TryDeleteEmpty(TrashOf(s.Library));
        return failure;
    }

    /// <see cref="Sweep"/> without holding up the window: what to sweep is listed now (so a Delete made meanwhile
    /// isn't touched), recycled on a worker thread, then the empty trash folder is tidied on the caller's thread.
    public static async Task<int> SweepAsync(string libraryRoot, IEnumerable<string>? keep = null, Action<string>? recycle = null)
    {
        var how = recycle ?? RecycleFolder;
        var stale = Leftovers(libraryRoot, keep);
        if (stale.Count == 0) { TryDeleteEmpty(TrashOf(libraryRoot)); return 0; }
        int n = await Task.Run(() =>
        {
            int done = 0;
            foreach (var d in stale)
            {
                try { how(d); done++; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { }
            }
            return done;
        });
        TryDeleteEmpty(TrashOf(libraryRoot));
        return n;
    }

    /// The stashes in the trash, except those in <paramref name="keep"/>.
    static List<string> Leftovers(string libraryRoot, IEnumerable<string>? keep)
    {
        string trash = TrashOf(libraryRoot);
        if (!Directory.Exists(trash)) return [];
        var kept = new HashSet<string>((keep ?? []).Select(k => Path.TrimEndingDirectorySeparator(Path.GetFullPath(k))), StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateDirectories(trash).Where(d => !kept.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(d)))).ToList();
    }

    /// The Undo toast's words: "Alpha's files are back", plus what stayed out after a Clear because the mod got a
    /// newer one of it during the Undo time.
    public static string RestoredText(string name, IReadOnlyList<string> keptOut) => keptOut.Count == 0
        ? $"{name}'s files are back"
        : $"{name}'s files are back, except {string.Join(", ", keptOut)} (changed since the Clear, so the newer one was kept)";

    /// At start-up: whatever is still in the trash (the app closed before its Undo time was up) goes to the Recycle
    /// Bin, except the stashes in <paramref name="keep"/> (an Undo still on offer). Returns how many went.
    public static int Sweep(string libraryRoot, IEnumerable<string>? keep = null, Action<string>? recycle = null)
    {
        string trash = TrashOf(libraryRoot);
        int n = 0;
        foreach (var d in Leftovers(libraryRoot, keep))
        {
            try { (recycle ?? RecycleFolder)(d); n++; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { }
        }
        TryDeleteEmpty(trash);
        return n;
    }

    /// Sends a folder to the Recycle Bin (macOS: ~/.Trash; Linux: $XDG_DATA_HOME/Trash/files), without any window
    /// (no progress, no confirm, no error dialog: a failure is thrown as an IOException for the caller to log).
    public static void RecycleFolder(string path)
    {
        if (OperatingSystem.IsWindows()) { RecycleFolderWindows(path); return; }
        RecycleFolderUnix(path);
    }

    [SupportedOSPlatform("windows")]
    static void RecycleFolderWindows(string path)
    {
        var op = new ShFileOp
        {
            Func = FO_DELETE,
            From = Path.GetFullPath(path) + "\0",   // the list ends with two NULs (the marshaller adds the second)
            Flags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };
        int r = SHFileOperation(ref op);
        if (op.AnyAborted) throw new OperationCanceledException($"Moving {path} to the Recycle Bin was stopped.");
        if (r != 0) throw new IOException($"Couldn't move {path} to the Recycle Bin (error 0x{r:X}).");
    }

    static void RecycleFolderUnix(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string trashFiles;
        string? trashInfo = null;
        if (OperatingSystem.IsMacOS())
        {
            if (string.IsNullOrEmpty(home) || !Path.IsPathFullyQualified(home))
                throw new IOException("Couldn't find the user's home folder for Trash.");
            trashFiles = Path.Combine(home, ".Trash");
        }
        else
        {
            string? xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            string dataHome;
            if (!string.IsNullOrWhiteSpace(xdgData) && Path.IsPathFullyQualified(xdgData))
                dataHome = xdgData;
            else if (!string.IsNullOrEmpty(home) && Path.IsPathFullyQualified(home))
                dataHome = Path.Combine(home, ".local", "share");
            else
                throw new IOException("Couldn't find the user's home or XDG data folder for Trash.");
            trashFiles = Path.Combine(dataHome, "Trash", "files");
            trashInfo = Path.Combine(dataHome, "Trash", "info");
        }
        if (!Path.IsPathFullyQualified(trashFiles))
            throw new IOException($"Trash folder path isn't rooted: {trashFiles}");
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (string.IsNullOrEmpty(Path.GetFileName(full)) || full.Equals(Path.GetPathRoot(full), cmp))
            throw new IOException($"Can't move filesystem root {path} to Trash.");
        string trashFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trashFiles));
        if (IsSameOrAncestor(full, trashFull, cmp) || IsSameOrAncestor(CanonicalPath(full), CanonicalPath(trashFull), cmp))
            throw new IOException($"Can't move {path} into its own Trash folder ({trashFiles}).");
        Directory.CreateDirectory(trashFiles);
        string name = Path.GetFileName(full);
        bool Collides(string destPath) => EntryExists(destPath) || (trashInfo != null && EntryExists(Path.Combine(trashInfo, Path.GetFileName(destPath) + ".trashinfo")));
        string dest = Path.Combine(trashFiles, name);
        if (Collides(dest))
        {
            string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            dest = Path.Combine(trashFiles, $"{name}-{stamp}");
            for (int i = 2; Collides(dest); i++)
                dest = Path.Combine(trashFiles, $"{name}-{stamp}-{i}");
        }
        MoveToTrash(full, dest);
        if (trashInfo != null) WriteTrashInfo(trashInfo, Path.GetFileName(dest), full);
    }

    static bool IsSameOrAncestor(string ancestor, string descendant, StringComparison cmp)
    {
        string a = Path.TrimEndingDirectorySeparator(ancestor);
        string d = Path.TrimEndingDirectorySeparator(descendant);
        if (d.Equals(a, cmp)) return true;
        string prefix = a.EndsWith(Path.DirectorySeparatorChar) ? a : a + Path.DirectorySeparatorChar;
        return d.StartsWith(prefix, cmp);
    }

    /// Resolves symlinked path segments (such as /tmp -> /private/tmp or /home -> /var/home) for existing ancestors,
    /// falling back to the unresolved full path if a segment doesn't exist yet or can't be inspected.
    static string CanonicalPath(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || full.Equals(root, StringComparison.Ordinal)) return full;
        string current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                if (File.ResolveLinkTarget(current, returnFinalTarget: true) is { } target)
                    current = Path.TrimEndingDirectorySeparator(target.FullName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return current;
    }

    static bool EntryExists(string p)
    {
        if (Directory.Exists(p) || File.Exists(p)) return true;
        try { return new FileInfo(p).LinkTarget != null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static void MoveToTrash(string full, string dest)
    {
        string? topLink = null;
        try { topLink = new FileInfo(full).LinkTarget; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (topLink != null)
        {
            bool isDir = Directory.Exists(full);
            try { if (isDir) Directory.Move(full, dest); else File.Move(full, dest); return; }
            catch (IOException) when (EntryExists(full) && !EntryExists(dest))
            {
                if (isDir) { Directory.CreateSymbolicLink(dest, topLink); Directory.Delete(full); }
                else { File.CreateSymbolicLink(dest, topLink); File.Delete(full); }
                return;
            }
        }
        if (File.Exists(full))
        {
            try { File.Move(full, dest); return; }
            catch (IOException) when (File.Exists(full) && !EntryExists(dest))
            {
                try { File.Copy(full, dest); }
                catch { try { if (File.Exists(dest)) File.Delete(dest); } catch { } throw; }
                File.Delete(full);
                return;
            }
        }
        try { Directory.Move(full, dest); }
        catch (IOException) when (Directory.Exists(full) && !EntryExists(dest))
        {
            // cross-volume move: copy into Trash (preserving symlinks without following them), then remove the source
            try { CopyDirectory(full, dest); }
            catch { try { if (Directory.Exists(dest)) Directory.Delete(dest, true); } catch { } throw; }
            Directory.Delete(full, true);
        }
    }

    static void CopyDirectory(string src, string dst)
    {
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        string canonSrc = CanonicalPath(src), canonDst = CanonicalPath(dst);
        if (IsSameOrAncestor(src, dst, cmp) || IsSameOrAncestor(canonSrc, canonDst, cmp))
            throw new IOException($"Can't copy {src} into {dst} because the destination is inside the source.");
        CopyDirectoryCore(src, dst, canonDst, cmp);
    }

    static void CopyDirectoryCore(string src, string dst, string stopDir, StringComparison cmp)
    {
        Directory.CreateDirectory(dst);
        foreach (var entry in new DirectoryInfo(src).EnumerateFileSystemInfos())
        {
            string target = Path.Combine(dst, entry.Name);
            if (entry.LinkTarget is { } link)
            {
                if (entry is DirectoryInfo) Directory.CreateSymbolicLink(target, link);
                else File.CreateSymbolicLink(target, link);
            }
            else if (entry is DirectoryInfo)
            {
                if (IsSameOrAncestor(CanonicalPath(entry.FullName), stopDir, cmp))
                    throw new IOException($"Can't copy {entry.FullName} into its own destination ({stopDir}).");
                CopyDirectoryCore(entry.FullName, target, stopDir, cmp);
            }
            else
                File.Copy(entry.FullName, target);
        }
    }

    static void WriteTrashInfo(string infoDir, string entryName, string originalPath)
    {
        try
        {
            Directory.CreateDirectory(infoDir);
            string encoded = string.Join('/', originalPath.Split('/').Select(Uri.EscapeDataString));
            string body = $"[Trash Info]\nPath={encoded}\nDeletionDate={DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)}\n";
            File.WriteAllText(Path.Combine(infoDir, entryName + ".trashinfo"), body);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    const uint FO_DELETE = 3;
    const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    struct ShFileOp
    {
        public IntPtr Hwnd;
        public uint Func;
        public string From;
        public string? To;
        public ushort Flags;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] public bool AnyAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [SupportedOSPlatform("windows")]
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    static extern int SHFileOperation(ref ShFileOp op);

    static void TryDeleteEmpty(string dir)
    {
        try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
