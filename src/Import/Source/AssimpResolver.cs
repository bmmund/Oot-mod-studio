using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OotModStudio.Import.Source;

/// Configures native Assimp resolution on macOS and Linux. AssimpNet 5.0.0-beta1 ships win-x86, win-x64, linux-x64
/// and osx-x64 binaries, omits osx-arm64 and linux-arm64, loads libassimp via dlopen() through
/// <see cref="Assimp.Unmanaged.AssimpLibrary.Instance"/>'s resolver, and P/Invokes <c>libdl.so</c> on Linux (which
/// needs redirecting to <c>libdl.so.2</c> or <c>libc.so.6</c> when <c>libc6-dev</c> is not installed).
internal static class AssimpResolver
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        RegisterUnix();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void RegisterUnix()
    {
        try { NativeLibrary.SetDllImportResolver(typeof(Assimp.AssimpContext).Assembly, Resolve); }
        catch (InvalidOperationException) { }
        try
        {
            var resolver = Assimp.Unmanaged.AssimpLibrary.Instance.Resolver;
            resolver.SetProbingPaths(ProbingDirs());
            resolver.SetFallbackLibraryNames(LibraryNames());
        }
        catch (PlatformNotSupportedException) { }
    }

    static string[] ProbingDirs()
    {
        string baseDir = AppContext.BaseDirectory;
        var arch = RuntimeInformation.ProcessArchitecture;
        if (OperatingSystem.IsMacOS())
        {
            return arch switch
            {
                Architecture.Arm64 => [Path.Combine(baseDir, "runtimes", "osx-arm64", "native"), baseDir, "/opt/homebrew/lib", "/usr/local/lib"],
                Architecture.X64 => [Path.Combine(baseDir, "runtimes", "osx-x64", "native"), baseDir, "/usr/local/lib"],
                _ => [baseDir, "/opt/homebrew/lib", "/usr/local/lib"],
            };
        }
        return arch switch
        {
            Architecture.X64 => [Path.Combine(baseDir, "runtimes", "linux-x64", "native"), baseDir, "/usr/local/lib", "/usr/lib/x86_64-linux-gnu", "/usr/lib64", "/usr/lib"],
            Architecture.Arm64 => [Path.Combine(baseDir, "runtimes", "linux-arm64", "native"), baseDir, "/usr/local/lib", "/usr/lib/aarch64-linux-gnu", "/usr/lib64", "/usr/lib"],
            _ => [baseDir, "/usr/local/lib", "/usr/lib64", "/usr/lib"],
        };
    }

    static string[] LibraryNames() => OperatingSystem.IsMacOS()
        ? ["libassimp.dylib", "libassimp.5.dylib"]
        : ["libassimp.so.5", "libassimp.so"];

    static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (OperatingSystem.IsLinux() && (libraryName.Equals("libdl.so", StringComparison.Ordinal) || libraryName.Equals("libdl", StringComparison.Ordinal)))
        {
            if (NativeLibrary.TryLoad("libdl.so.2", assembly, searchPath, out var dl)) return dl;
            if (NativeLibrary.TryLoad("libc.so.6", assembly, searchPath, out var libc)) return libc;
            return IntPtr.Zero;
        }
        if (!libraryName.Contains("assimp", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
        var names = LibraryNames();
        foreach (var dir in ProbingDirs())
            foreach (var name in names)
                if (TryLoadPath(Path.Combine(dir, name)) is var h && h != IntPtr.Zero) return h;
        foreach (var bare in names)
            if (NativeLibrary.TryLoad(bare, assembly, searchPath, out var h)) return h;
        return IntPtr.Zero;
    }

    static IntPtr TryLoadPath(string path) => File.Exists(path) && NativeLibrary.TryLoad(path, out var handle) ? handle : IntPtr.Zero;
}
