using System.Runtime.InteropServices;
using OotModStudio.Workspace;

namespace OotModStudio;

static class Program
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    /// The thread Main runs on (the app's window thread, and the CLI's). OpenGL windows can only be made there
    /// (GLFW refuses any other thread with an error dialog no catch sees). Null when Main never ran (test hosts).
    internal static int? MainThreadId { get; private set; }

    [STAThread]
    static int Main(string[] args)
    {
        MainThreadId = Environment.CurrentManagedThreadId;
        Gui.WindowsImageCodec.Register();
        Gui.WindowsAudioHost.Register();
        // "Open with" (or dragged onto the exe): any file or folder the app knows starts the GUI with it - a model on the
        // import screen, a mod package on the mod review, anything else where a drop of it goes (OpenAtStartup)
        var open = args.Length == 1 ? OpenWith(args[0]) : null;
        if (args.Length > 0 && open == null)
        {
            // WinExe has no console of its own; borrow the parent's when run from a terminal.
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            Gui.WindowsCliHost.Register();
            return Cli.Run(args);
        }
        ApplicationConfiguration.Initialize();
        // Any unexpected error is written to %APPDATA%\<profile>\crash.log (AppPaths.Roaming) and shown, instead of closing silently.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Report(e.Exception, fatal: false);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception, fatal: true);
        TaskScheduler.UnobservedTaskException += (_, e) => { Report(e.Exception, fatal: false, quiet: true); e.SetObserved(); };
        // one window per copy, whatever the close-to-tray switch says (architecture review B5): a second start brings
        // the running window forward, hidden or not, and ends (two windows would each write library.json); "Open with"
        // hands the file to it. The claim and the listener come first, before the slow window is built: a second
        // start during it is queued (StartRequests) and honoured once the window is on screen.
        string exe = Application.ExecutablePath;
        using var claim = SingleInstance.Claim(exe);
        var requests = new StartRequests();
        using var listen = claim != null ? SingleInstance.Listen(exe, requests.Post) : null;
        if (HandedToFirst(claim, exe, args.Length == 1 && open != null ? args[0] : null)) return 0;
        var cfg = StudioConfig.Load();
        // the look first: the window's fields are built for the design that is on
        Gui.MainForm.ApplyLook(cfg);
        // settings that couldn't be read (B10): the user is told and chooses, before anything can be saved
        if (Gui.SettingsProblem.Settle(cfg, StudioConfig.Load, Path.GetDirectoryName(StudioConfig.FilePath) ?? AppPaths.Roaming,
                Gui.SettingsProblem.AskOnScreen) is not { } settled) return 0;
        if (!ReferenceEquals(settled, cfg)) Gui.MainForm.ApplyLook(cfg = settled);   // read again (Try again): its own look
        // the two required tools (Switch Toolbox, the RESTBL Calculator) come before the main window, which uses their
        // libraries: missing or unusable, the user downloads or chooses them first (Tools.RequiredTools)
        // (tools an update moved are found again first: Repair.ToolRepair)
        Repair.ToolRepair.Settle(cfg);
        if (!Gui.RequiredToolsWindow.Ask(cfg)) return 0;
        return StartWindow(cfg, open, claim, requests);
    }

    /// The main window, once the settings and the required tools are settled. A method of its own, so nothing of the
    /// main window is loaded before the tools are.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int StartWindow(StudioConfig cfg, Import.FileIdentity? open, Mutex? claim, StartRequests requests)
    {
        var (openModel, openMod, other) = open is { } o ? StartWith(o) : (null, null, null);
        // the window uses these settings (one copy: the choice above stands for its saves)
        var form = new Gui.MainForm(openModel, openMod, cfg);
        if (other != null) form.OpenAtStartup(other);
        form.TakeStartRequests(requests);
        // the first start of a new build (folder + version) asks once about a desktop shortcut (NewBuildShortcut).
        // After the window is on screen and has painted, so start-up isn't held up by it; never under tests, in a
        // second copy (no claim), or from a bin\/obj\ build output (decided in NewBuildShortcut.Offer)
        bool onlyCopy = claim != null;
        void OfferShortcut(object? s, EventArgs e)
        {
            form.Shown -= OfferShortcut;
            form.BeginInvoke(() => Gui.FirstRunShortcut.Offer(form, cfg, onlyCopy));
        }
        form.Shown += OfferShortcut;
        form.Shown += (_, _) => form.StartCleaning();
        Application.Run(form);
        return 0;
    }

    /// A second start: true when the running start of this copy took it (it shows its window, and opens
    /// <paramref name="openPath"/> when one is given), so this one ends. The close-to-tray switch plays no part. False
    /// for the first start, or when the first doesn't answer within <paramref name="waitMs"/> (then this one starts a
    /// window of its own, as before).
    internal static bool HandedToFirst(Mutex? claim, string exe, string? openPath, int waitMs = 3000) =>
        claim == null && SingleInstance.AskFirst(exe, openPath, waitMs);

    /// The path "Open with" gave, identified; null when it is no file or folder the app knows (then it is a command).
    internal static Import.FileIdentity? OpenWith(string arg)
    {
        // a full path only: Explorer's Open with and a drop onto the exe always give one. A bare word is a command,
        // even where a folder of that name exists ("mods" run from the folder holding "Mods" opened a
        // window and imported the mod library as a mod)
        if (!Path.IsPathFullyQualified(arg)) return null;
        if (!File.Exists(arg) && !Directory.Exists(arg)) return null;
        var id = Import.FileIdentification.Identify(arg);
        return id.Kind == Import.FileKind.Unknown ? null : id;
    }

    /// How the window starts with it: a model file on the import screen, a mod on the mod review, anything else
    /// (a dump, a game file, a 3DS file, a folder or archive holding a model, an animation) the way a drop of it goes.
    internal static (string? Model, string? Mod, string? Other) StartWith(Import.FileIdentity id) => id.Kind switch
    {
        Import.FileKind.SourceModel or Import.FileKind.OtrPack when !id.InContainer => (id.Path, null, null),
        Import.FileKind.ArchiveMod or Import.FileKind.FolderMod => (null, id.Path, null),
        _ => (null, null, id.Path),
    };

    static void Report(Exception? e, bool fatal, bool quiet = false)
    {
        try
        {
            var dir = AppPaths.Roaming;
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {(fatal ? "FATAL" : "error")}: {e}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }
        // a required tool that was moved or deleted while the app ran, or is the wrong build: said plainly
        if (!quiet && Tools.RequiredTools.Explain(e) is { } tool) { MessageBox.Show(tool, "OoT Mod Studio", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        if (!quiet) MessageBox.Show($"Something went wrong:{Environment.NewLine}{Environment.NewLine}{e?.Message}{Environment.NewLine}{Environment.NewLine}Details were saved to {Path.Combine(AppPaths.Roaming, "crash.log")}.", "OoT Mod Studio", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
