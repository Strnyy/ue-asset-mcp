# ue-asset-mcp

[![Build](https://github.com/Strnyy/ue-asset-mcp/actions/workflows/build.yml/badge.svg)](https://github.com/Strnyy/ue-asset-mcp/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

An [MCP](https://modelcontextprotocol.io) server that lets an AI client such as Claude Code look inside
**Unreal Engine games** (UE4 and UE5, `.pak` and IoStore `.utoc`) the way [FModel](https://github.com/4sval/FModel)
does: browse, search, read properties, preview textures and export meshes, textures, animations and materials.
It is built on [CUE4Parse](https://github.com/FabianFG/CUE4Parse), the library FModel itself uses.

What it adds on top of a viewer is a **mod author's toolkit**:

- **`mod_overrides`**: what each installed mod replaces or adds, and every **conflict** where two mods ship the
  same file (including the warning that equal-priority mods are resolved by load order).
- **`diff_asset`**: what a mod actually changes in an asset (property by property, against the original), or what
  a game patch changed, compared with properties saved before the update.
- **`find_references`**: which packages use an asset, something FModel cannot show.
- **Clean exports**: installed mods are left out of the mount by default, so you always export the originals;
  bulk export has filters, a dry run and a file limit.
- **Several games** in one config, switched at runtime with `open_game`, and **`detect_game`** to set up a new one
  (archives, project, engine version, which AES keys are needed).

> **Read-only.** The server only reads game archives and writes exports to a folder you choose. It never modifies
> game files, does not inject into or talk to a running game, and is **not** a tool for bypassing protection,
> anti-cheat or encryption: it does not find or crack keys. Use it with games you own, supply keys yourself,
> respect each game's terms of service and do not redistribute extracted assets.

## Tools

| Tool | What it does |
|---|---|
| **Games** | |
| `list_games` | Game profiles from the config and which one is open (keys are never shown) |
| `open_game` | Switch to a profile, or open any install folder + UE version, without restarting |
| `detect_game` | Inspect an install folder: archives, project, engine version, suggested `EGame`, needed AES keys |
| `status` / `reload` | Mount state; remount with or without installed mods |
| `list_archives` | Archives with mount state, encryption, key GUID, priority, mod flag |
| **Browse and inspect** | |
| `list_directory` | Folder tree like FModel (`<Project>/Content/...` or `/Game/...`) |
| `search_files` | Like FModel's Ctrl+Shift+F: all words must appear in the path, or `regex=true` |
| `package_info` | Exports + classes, hard dependencies, soft references, source archive |
| `get_properties` | FModel's JSON properties view; big results are saved to a file |
| `read_text` | `.ini`, `.json`, `.txt`, ... from the archives |
| `find_references` | Which packages in a folder import an asset |
| `preview_texture` | Returns a texture as an image the client can look at |
| **Modding** | |
| `mod_overrides` | Per mod: overridden and new files; conflicts between mods and who wins |
| `diff_asset` | Property diff: mod vs original, two assets, or asset vs saved JSON (patch diff) |
| **Export** | |
| `export_assets` | `auto` (png / psk / psa / glTF / materials, JSON fallback), `json`, `raw` (.uasset/.uexp/.ubulk) |
| `export_folder` | Bulk export with `nameFilter` / `extensions` / `classFilter`, `dryRun`, `maxFiles` |

Exports keep the game layout (`<Project>\Content\...`) under `OutputDirectory`, unless a call passes `outputDir`.

### Example prompts

- *"Detect the game in `D:\Games\SomeGame` and open it."*
- *"Which of my installed mods conflict, and which one wins?"*
- *"What does the Grimmjow mod change in `MI_1026001_Body` compared to the original?"*
- *"Export the skeletal mesh, textures and materials of character 1026 skin 1026001 as glTF."*

## Requirements

- Windows, [.NET 10 SDK](https://dotnet.microsoft.com/download), Git
- Optional: CMake + a C++ toolchain (e.g. Visual Studio Build Tools) to build `CUE4Parse-Natives.dll`, which
  CUE4Parse needs for ACL-compressed animations. Without CMake the native step is skipped (or set
  `CUE4PARSE_SKIP_NATIVE=1`); everything except animation decoding still works.

Or download a ready-built zip from [Releases](https://github.com/Strnyy/ue-asset-mcp/releases).

## Setup

### 1. Clone and build

```powershell
git clone --recursive https://github.com/Strnyy/ue-asset-mcp.git
```

```powershell
dotnet publish ue-asset-mcp\UeAssetMcp -c Release -o ue-asset-mcp\bin
```

If you cloned without `--recursive`, run `git submodule update --init --recursive` first. If CMake is not on
`PATH` but comes with Visual Studio, prepend its folder, e.g.
`...\Microsoft Visual Studio\<ver>\BuildTools\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin`.

Run the tests with `dotnet test --project tests\UeAssetMcp.Tests`.

### 2. Configuration

Copy `config.example.json` to `config.json` (next to this README; it is git-ignored). List your games under
`Games`; `DefaultGame` is opened on start. You can also skip the config and use `detect_game` + `open_game`.

| Key (per game) | Meaning |
|---|---|
| `GameDirectory` | Install folder (searched recursively for `.pak`/`.utoc`) |
| `Game` | CUE4Parse `EGame`: `GAME_UE5_3`, `GAME_UE4_27`, ... or a game-specific one (`detect_game` suggests it) |
| `TexturePlatform` | `DesktopMobile` for PC |
| `AesKey` | Main AES key, or **`env:VARIABLE`** to read it from an environment variable (recommended) |
| `DynamicKeys` | Extra keys: pak GUID → key (or `env:VARIABLE`) |
| `Mappings` | `.usmap` file for unversioned UE5 games (relative paths resolve against the config folder) |
| `Language` | Localization to load, or empty to skip |
| `IncludeMods` | Mount installed mods on start (default `false`) |
| `ModArchivePatterns` | Wildcards for mod archives (default `*/Paks/mods/*`, `*/Paks/~mods/*`, `*/LogicMods/*`) |

Shared keys: `OutputDirectory`, `OodleDll`, `ZlibDll`, `LogDirectory`. The older single-game layout (the game's
keys at the top level) still works and appears as the profile `default`.

The server finds `config.json` by walking up from the exe folder; you can also pass `--config <path>` or set
`UE_ASSET_MCP_CONFIG`.

**AES keys.** Many games encrypt their archives. Keys are never part of this repo, never shown by the tools and
should not be pasted into the chat: put them in `config.json` or, better, in an environment variable referenced
as `env:NAME`. Use the same key you would enter in FModel; for many games the modding community publishes it per
patch. `detect_game` tells you whether a key is needed and which key GUIDs the archives use.

**Mappings (`.usmap`).** UE5 games with unversioned packages need a mappings file matching the game build to read
properties. Get it the same way you do for FModel (community-shared per patch, or generated with a usmap dumper
from your own installed game) and point `Mappings` at it.

**Native DLLs.** Put `oodle-data-shared.dll` and `zlib-ng2.dll` in `native/` (FModel downloads them into its
`Output\.data` folder; copy them from there). If they are missing, CUE4Parse tries to download them itself. They
are not redistributed here.

### 3. Register in Claude Code

```powershell
claude mcp add ue-assets --scope user -- "C:\path\to\ue-asset-mcp\bin\ue-asset-mcp.exe"
```

With a config elsewhere:

```powershell
claude mcp add ue-assets --scope user -- "C:\path\to\ue-asset-mcp\bin\ue-asset-mcp.exe" --config "C:\path\to\config.json"
```

Any MCP client that runs stdio servers works the same way. The server mounts the default game in the background
on start; `status` shows when it is ready.

## After a game update

1. Update the AES key and `.usmap` if they changed.
2. If parsing breaks, move CUE4Parse to a newer commit and rebuild:

```powershell
git -C CUE4Parse fetch; git -C CUE4Parse checkout <commit>; git submodule update --init --recursive
```

To see what the patch changed in an asset, save its properties before updating
(`get_properties` with `saveToFile=true`) and afterwards run `diff_asset` with `right` set to the saved `.json`.

## Project layout

| Path | Contents |
|---|---|
| `UeAssetMcp/` | The server: MCP tools (`Tools.cs`, `GameTools.cs`, `ModTools.cs`), mounting (`ProviderService.cs`), config, game detection, JSON diff, export |
| `tests/UeAssetMcp.Tests/` | xUnit tests for config, detection and diffing |
| `CUE4Parse/` | Git submodule, pinned |
| `.github/workflows/` | CI build + tests; release zip on `v*` tags |

## License

The code in this repository (everything outside `CUE4Parse/`) is under the [MIT License](LICENSE).

[CUE4Parse](https://github.com/FabianFG/CUE4Parse) is included as a git submodule and is a separate project under
its own license (Apache-2.0, see `CUE4Parse/LICENSE` and `CUE4Parse/NOTICE`), as are its dependencies. Games and
their assets belong to their respective owners; this project is not affiliated with or endorsed by Epic Games or
any game publisher.
