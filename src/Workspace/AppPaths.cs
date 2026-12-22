namespace OotModStudio.Workspace;

// OWNER: P0
/// Where the app keeps its own files. Every folder under %APPDATA%, %LOCALAPPDATA% and the temp folder comes from
/// here, so they all share the one profile name. ProfileTests greps the source for any folder left out.
public static class AppPaths
{
    /// The profile folder name.
    public const string MainProfile = "OotModStudio";

    public static string Profile => MainProfile;

    /// %APPDATA%\&lt;profile&gt; (macOS: ~/Library/Application Support/&lt;profile&gt;; Linux: $XDG_CONFIG_HOME/&lt;profile&gt;):
    /// config.json, the catalog cache, modes.json, crash.log.
    public static string Roaming => Path.Combine(RoamingBase(), Profile);
    /// %LOCALAPPDATA%\&lt;profile&gt; (macOS: ~/Library/Caches/&lt;profile&gt;; Linux: $XDG_DATA_HOME/&lt;profile&gt;):
    /// drafts, caches, the tools the app installs, game-update data.
    public static string Local => Path.Combine(LocalBase(), Profile);
    /// %TEMP%\&lt;profile&gt;: throwaway copies (inspected packages, read-only originals, export staging).
    public static string Temp => Path.Combine(Path.GetTempPath(), Profile);

    static string RoamingBase()
    {
        if (OperatingSystem.IsWindows()) return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (OperatingSystem.IsMacOS()) return Path.Combine(Home(), "Library", "Application Support");
        return Xdg("XDG_CONFIG_HOME", ".config");
    }

    static string LocalBase()
    {
        if (OperatingSystem.IsWindows()) return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (OperatingSystem.IsMacOS()) return Path.Combine(Home(), "Library", "Caches");
        return Xdg("XDG_DATA_HOME", ".local", "share");
    }

    static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    static string Xdg(string env, params string[] fallback)
    {
        string? value = Environment.GetEnvironmentVariable(env);
        return !string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value)
            ? value
            : Path.Combine([Home(), .. fallback]);
    }
}
