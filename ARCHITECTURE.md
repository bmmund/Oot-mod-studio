# Architecture

OoT Mod Studio separates its game-data and mod-pipeline logic (`OotModStudio.Core`, pure `net10.0`) from the cross-platform CLI (`OotModStudio.Cli`) and the Windows desktop interface (`OotModStudio`), so the same core engine serves the WinForms app, cross-platform CLI automation, and external front-ends without duplicating business logic.

## Layered architecture

```text
+-------------------------------------------------------------------------+
| 1. Clients                                                              |
|    WinForms Desktop App  |  CLI / CI  |  External UIs (Tauri, Godot,    |
|                          |            |  Avalonia in separate repos)    |
+-------------------------------------------------------------------------+
                                   |
                                   v
+-------------------------------------------------------------------------+
| 2. Adapters / Transports                                                |
|    OotModStudio.csproj     (net10.0-windows WinForms + OpenTK host)     |
|    OotModStudio.Cli.csproj (net10.0 cross-platform console host)        |
|    External host adapters  (IPC / JSON-RPC bridge, custom codecs/audio) |
+-------------------------------------------------------------------------+
                                   |
                                   v
+-------------------------------------------------------------------------+
| 3. Client-Agnostic Core Interface                                       |
|    Studio, Cli, CliHostHooks, ImageCodec, VoicePreview, ModLibrary,     |
|    ModelSwap, ScheduleSession, AudioCatalog, workspace/import APIs      |
+-------------------------------------------------------------------------+
                                   |
                                   v
+-------------------------------------------------------------------------+
| 4. OotModStudio.Core (pure net10.0 class library)                       |
|    BFRES/BNTX/SARC/NUP/Zstd containers, RESTBL generation, 3D model     |
|    import & skeleton fit, animation retargeting, pure-C# Tegra          |
|    deswizzle & texture codec, SFNT font metrics, dialogue, schedules,   |
|    audio/Opus, mod install & conflict checks                            |
+-------------------------------------------------------------------------+
                                   |
                                   v
+-------------------------------------------------------------------------+
| 5. Runtime Tools & NuGet                                                |
|    User-downloaded Switch Toolbox & RESTBL Calculator (loaded at run    |
|    time via RequiredTools) + ZstdSharp.Port, YamlDotNet, AssimpNet,     |
|    BCnEncoder.Net, NVorbis, Concentus, System.IO.Hashing                |
+-------------------------------------------------------------------------+
```

## Three-project boundary

`OotModStudio.slnx` builds three projects sharing the repository root:

* **`OotModStudio.Core.csproj`** — pure `net10.0` class library containing all UI-independent domain code: `src/**/*.cs` excluding `src/CliProgram.cs` and the Windows host paths below, plus three pure domain helpers (`src/Gui/Catalog/PartGroups.cs`, `src/Gui/Catalog/ClipPlayback.cs`, and `src/Preview/Render/JointPoses.cs`). Enforces `CA1416` (platform compatibility) as a compile error (`WarningsAsErrors`) so unguarded OS-specific calls cannot enter Core. Owns the core NuGet dependencies and grants `InternalsVisibleTo` to `OotModStudio` and `OotModStudio.Tests`.
* **`OotModStudio.Cli.csproj`** — thin cross-platform console host (`Exe`, `net10.0`) referencing `OotModStudio.Core.csproj`. Compiles only `src/CliProgram.cs` (`OotModStudio.Cli.Run(args)`) and copies the licence files, building and running natively on Linux, macOS, and Windows.
* **`OotModStudio.csproj`** — Windows desktop `WinExe` (`net10.0-windows`, `UseWindowsForms=true`) referencing `OotModStudio.Core.csproj`. It compiles only the Windows UI, OpenGL, GDI+, and winmm host files:
  * `src/Gui/**/*.cs` (excluding `PartGroups.cs` and `ClipPlayback.cs`)
  * `src/Preview/Render/**/*.cs` (OpenTK viewport, shaders, and offscreen rendering, excluding `JointPoses.cs`)
  * `src/Program.cs`
  * `src/Workspace/DesktopShortcut.cs`, `NewBuildShortcut.cs`, and `SingleInstance.cs`
  * `src/Dialogue/TextBox/TextBoxPainter.cs` and `src/Sound/Audio/WavePlayer.cs`
  It adds `OpenTK` and `OpenTK.GLControl`, the application icon, licence copies, and embedded guide artwork.

### Why `src/` paths stay in place

All three `.csproj` files use explicit `<Compile>` lists over the existing `src/` tree rather than moving files into separate top-level project folders. Keeping paths stable preserves `git blame` history, avoids merge conflicts with active feature work, and maintains full type and namespace compatibility with the external `OotModStudio.Tests` project.

`Directory.Build.props` isolates each project's intermediate output under `obj/<ProjectName>/` (preventing `project.assets.json` collisions) and excludes `bin/**` and `obj/**` from default item globs, while keeping `OotModStudio`'s default output path (`bin/<Configuration>/net10.0-windows/`) unchanged and routing other projects to `bin/<ProjectName>/<Configuration>/<TargetFramework>/`. Because all three `.csproj` files sit at the repository root, pass an explicit target to `dotnet`:

```
dotnet build OotModStudio.Core.csproj -c Release
dotnet build OotModStudio.Cli.csproj -c Release
dotnet build OotModStudio.slnx -c Release
dotnet publish OotModStudio.csproj -c Release -r win-x64 --self-contained false
```

## Host-registered seams and cross-platform primitives

Platform-specific capabilities stay outside `OotModStudio.Core` behind small runtime seams, while core decoding and layout logic runs in managed C# on every OS:

* **`CliHostHooks`** (`src/CliHostHooks.cs`) — optional delegates for CLI commands that need offscreen 3D rendering, GDI+ drawing, or WinForms screenshots (model renders, contact sheets, schedule timelines, and UI themes). On Windows, `Program.Main` calls `Gui.WindowsCliHost.Register()` (`src/Gui/WindowsCliHost.cs`) before `Cli.Run(args)`. In headless hosts, hooks remain `null`: non-visual commands run normally, and calling a render or screenshot command fails cleanly via `CliHostHooks.Require` with `PlatformNotSupportedException`.
* **`ImageCodec`** (`src/Preview/Textures/ImageCodec.cs`) — public `Decoder` and `PngEncoder` delegates for encoded raster formats (PNG, JPG, BMP, GIF, TIFF) so Core stays free of `System.Drawing` and extra image packages. Wired automatically on Windows via `[ModuleInitializer]` in `Gui.WindowsImageCodec` (`src/Gui/WindowsImageCodec.cs`); unregistered calls throw `PlatformNotSupportedException`.
* **`VoicePreview` playback hooks** (`src/Sound/VoicePreview.cs`) — `VoicePreview.Wav(...)` decodes BWAV voice cues (DSP-ADPCM) to standard 16-bit PCM WAV in managed code. Background playback goes through optional `PlayHook` and `StopHook` delegates, wired on Windows to winmm `WavePlayer` via `[ModuleInitializer]` in `Gui.WindowsAudioHost` (`src/Gui/WindowsAudioHost.cs`); without a registered audio host, `VoicePreview.Play` returns `false`.
* **Pure-C# `TegraSwizzle`** (`src/Preview/Textures/TegraSwizzle.cs`) — managed block-linear deswizzler for both Switch 1 (Tegra X1) and Switch 2 (Tegra Orin / `Ounc`) surfaces, removing any dependency on native `tegra_swizzle_x64.dll`.
* **SFNT `GameFont` metrics** (`src/Dialogue/TextBox/GameFont.cs`, `src/Dialogue/TextBox/TextBoxMetrics.cs`) — deobfuscates `.bfotf`/`.bfttf` game fonts and parses SFNT tables (`head`, `hhea`, `cmap`, `hmtx`) directly in managed code so dialogue wrapping and line-fit checks run cross-platform; Windows GDI vector outlines for painting are built lazily on the Windows host (`src/Gui/Schedule/GameFontOutlines.cs`).
* **OS guards and native Assimp resolution** — Windows-only behaviors (recycle-bin undo via `Shell32`, Windows emulator path probing, and Win32 tool resolvers) are guarded with `OperatingSystem.IsWindows()` and paired with cross-platform fallbacks. On Linux and macOS, `AssimpResolver` (`src/Import/Source/AssimpResolver.cs`) registers probing paths and `libdl` resolution in a `[ModuleInitializer]`.

## Required tools and compile-time references

Switch Toolbox (Syroot BFRES/BNTX managed assemblies) and the RESTBL Calculator (`RestblCalculator.Core`, `RstbSharp`, `SarcSharp`, `ZsDicSharp`) are downloaded by the user and are never committed to source or distributed in build outputs:

* **Build time:** `Directory.Build.props` points `$(ToolRefs)` at `../OotModStudio.Refs/`. When that folder is empty, `build/ToolRefs.targets` downloads the official releases once and extracts reference copies there.
* **No redistribution:** Every tool `<Reference>` sets `<Private>false</Private>`, so MSBuild compiles against the reference copies without ever copying any tool DLL into `bin/` or publish outputs.
* **Run time:** `RequiredTools` (`src/Tools/RequiredTools.cs`) registers an `AssemblyLoadContext.Default.Resolving` handler in a `[ModuleInitializer]`, loading the user's installed copies on demand.

## External clients and CI

External front-ends (such as Tauri, Godot, or Avalonia apps in separate repositories) and CI pipelines can reference `OotModStudio.Core.csproj` directly on `net10.0` — or invoke `OotModStudio.Cli` out-of-process — without pulling in WinForms, OpenTK, or Windows-only packages:

* **Custom image codec:** If a host imports PNG/JPG textures or exports glTF textures, set `ImageCodec.Decoder` and `ImageCodec.PngEncoder` at startup using the host's preferred image library (for example SkiaSharp, ImageSharp, or OS-native decoders).
* **Audio playback:** External hosts can play the 16-bit PCM WAV bytes returned by `VoicePreview.Wav(...)` through their own audio backend (or wire `VoicePreview` inside an assembly with access to its playback hooks).
* **Cross-platform CI:** `.github/workflows/ci.yml` builds `OotModStudio.Core.csproj` and `OotModStudio.Cli.csproj` and runs CLI smoke tests across Linux (`ubuntu-latest`), macOS (`macos-latest`), and Windows (`windows-latest`), builds the full `OotModStudio.slnx` Windows desktop app on `windows-latest`, and verifies that zero Syroot or RESTBL tool DLLs ever appear in `bin/`.
