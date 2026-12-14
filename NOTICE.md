# Third-party notices

OoT Mod Studio is licensed under the GNU Affero General Public License v3.0 (see `LICENSE`).
It uses the components below. The licence texts are in `THIRD-PARTY-LICENSES.txt`.

## Ryujinx: ASTC texture decoder (MIT)
Used for: `src/Preview/Textures` (ASTCDecoder.cs, ASTCDecoderException.cs, ASTCPixel.cs, BitArrayStream.cs,
IntegerEncoded.cs), adapted from Ryujinx by way of Switch Toolbox's bundled copy (source here, not a library) (C# port credited there to Ac_K).
Copyright (c) Ryujinx Team and Contributors. Licence: MIT.

## NUP Extractor (MIT)
Used for: reading .nup dumps. `src/Nup` is adapted from it. Copyright (c) 2026 ssola (SPIN0ZAi).
https://github.com/SPIN0ZAi/nup-extractor

## ZstdSharp.Port (MIT)
Used for: Zstandard compression. Copyright (c) 2021 Oleg Stepanischev.
https://github.com/oleg-st/ZstdSharp/blob/master/LICENSE

## YamlDotNet (MIT)
Used for: reading and writing YAML. Copyright (c) 2008, 2009, 2010, 2011, 2012, 2013, 2014 Antoine Aubry and
contributors. https://github.com/YamlDotNet/YamlDotNet/blob/master/LICENSE.txt

## System.IO.Hashing (MIT)
Used for: checksums. (c) Microsoft Corporation. https://licenses.nuget.org/MIT

## OpenTK and OpenTK.GLControl (MIT)
Used for: the 3D preview. Copyright (c) 2006-2019 Stefanos Apostolopoulos for the Open Toolkit project.
https://github.com/opentk/opentk/blob/master/LICENSE.md and https://github.com/opentk/GLControl/blob/master/LICENSE.md

## BCnEncoder.Net (Unlicense)
Used for: block-compressed textures. Public domain dedication.
https://github.com/Nominom/BCnEncoder.NET/blob/master/UNLICENSE

## NVorbis (MIT)
Used for: reading .ogg files. Copyright (c) 2020 Andrew Ward. https://github.com/NVorbis/NVorbis/blob/master/LICENSE

## AssimpNet and the assimp native library (BSD-3-Clause for assimp)
Used for: reading 3D model files. assimp: Copyright (c) 2006-2026, assimp team.
https://github.com/assimp/assimp/blob/master/LICENSE
AssimpNet: Copyright (c) 2012-2020 AssimpNet - Nicholas Woodfield. Licence: MIT (5.0.0-beta1,
https://www.nuget.org/packages/AssimpNet/5.0.0-beta1/License).

## .NET, CommunityToolkit.HighPerformance and GLFW
Included with the built app. .NET and CommunityToolkit: MIT, (c) .NET Foundation and Contributors. GLFW: zlib/libpng
licence, (c) 2002-2006 Marcus Geelnard, (c) 2006-2019 Camilla Löwy.

## OoT Randomizer: Link's vanilla joint offsets (MIT)
Used for: the N64 skeleton joint tables in `src/Import/Source/N64/N64Skeleton.cs`, taken from `Models.py`
(adultSkeleton / childSkeleton). Copyright (c) 2025 OoTRandomizer. Licence: MIT,
https://github.com/OoTRandomizer/OoT-Randomizer/blob/Dev/LICENSE

## N64 resource and symbol names
`src/Export/N64/N64Character.cs` and `src/Export/Otr/SohExport.cs` use the names Ship of Harkinian and
2 Ship 2 Harkinian load the player model by (e.g. `objects/object_link_boy`, `gLinkAdultWaistNearDL`). These are the
OoT/MM decompilation projects' symbol names (zeldaret), used only so exported packs replace the right resources. No
code or assets from those projects are included.

## Required downloads, not included: RESTBL Calculator and Switch Toolbox
The app needs these two free tools and includes neither their code nor their libraries. The user downloads them (the
app fetches their official GitHub releases on request) and the app loads their libraries from those downloads at run
time.

- RESTBL Calculator (AGPL-3.0), by BladesawStudios: RSTBTool (RestblCalculator.Core), RstbSharp, SarcSharp, ZsDicSharp
  and Yaz0Sharp (https://github.com/BladesawStudios). RESTBL Calculator: Mindstormman (development), with reverse
  engineering by Lord Bubbles and dt-12345 (https://gamebanana.com/tools/24830). SarcSharp and ZsDicSharp: also
  brendanhessels. Used for: the game's resource size table, zstd dictionaries and SARC archives. The app's
  `src/Restbl/RestblScan.cs` walks a mod's files the way RSTBTool's RestblGenerator does (adapted from it, AGPL-3.0);
  every size, comparison and table is the calculator's own.
- Switch Toolbox (GPL-3.0), by KillzXGaming and contributors, https://github.com/KillzXGaming/Switch-Toolbox. Used
  for: editing models by hand, and its Syroot libraries, which the app loads from Toolbox's `Lib` folder to read the
  game's model and texture containers: Syroot.NintenTools.NSW.Bfres and .NSW.Bntx ("(c) Syroot, licensed under MIT" in
  their file details), Syroot.Maths (MIT, Copyright (c) 2017-2018 Syroot) and Syroot.BinaryData (MIT, Copyright (c)
  2017-2020 Syroot).

## Tegra block-linear texture deswizzle
`src/Preview/Textures/TegraSwizzle.cs` implements NVIDIA Tegra X1 and Tegra Orin block-linear GOB addressing directly
in managed C#, matching the surface layout behaviour of `tegra_swizzle` by ScanMountGoat
(https://github.com/ScanMountGoat/tegra_swizzle). The code is this project's own; none of `tegra_swizzle`'s code or
binaries are included.

## Skeleton editor
How the preview's skeleton editor handles (turning and moving joints, axis locks, fine drags, the wheel's twist, the
joints' plain names) was modelled on the joint editor of LoZ Photomode (GPL-3.0), and `src/Preview/Render/JointPoses.cs`
reads and writes the text layout of its custom pose files. The code is this project's own; none of Photomode's is included.

## Guide artwork
`src/Gui/Guide/fairy.png` was drawn by this project's author and is covered by the project's licence.

## Concentus (BSD-3-Clause)
Used for: decoding the cutscene audio streams (Opus). Concentus 2.2.2, a managed port of libopus. Copyright (c)
Skype Limited, Xiph.Org Foundation, CSIRO, Microsoft Corporation, Jean-Marc Valin, Gregory Maxwell, Mark Borgerding,
Timothy B. Terriberry, Logan Stromberg and others. https://github.com/lostromb/concentus/blob/master/LICENSE
