# rivals-asset-mcp

[![Build](https://github.com/Strnyy/rivals-asset-mcp/actions/workflows/build.yml/badge.svg)](https://github.com/Strnyy/rivals-asset-mcp/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

An [MCP](https://modelcontextprotocol.io) server that does what [FModel](https://github.com/4sval/FModel) does
(browse, search, view properties, export) for **Marvel Rivals**, built on
[CUE4Parse](https://github.com/FabianFG/CUE4Parse), the library FModel itself uses. It lets an MCP client such
as Claude Code look into the game's `.pak`/`.utoc` archives and export assets for modding.

It is deliberately small and focused on a Marvel Rivals skin-modding workflow: installed mods are left out of the
mount by default so exports are the originals, `find_references` shows which packages use an asset, and bulk
export has filters, a dry run and a file limit so it never pulls in unrelated assets. The built executable is
`fmodel-mcp.exe` and the MCP server name is `fmodel`.

> **Read-only.** The server only reads the game's archives and writes exports to a folder you choose. It never
> modifies game files, does not inject into or talk to the running game, and is **not** a tool for bypassing
> the game's protection, anti-cheat or encryption. You need your own legally installed copy of the game and
> must supply the decryption key yourself; none is included here. Respect the game's terms of service and do
> not redistribute extracted assets.

## Tools

| Tool | What it does |
|---|---|
| `status` | Mount state, archive counts, whether mods are included |
| `reload` | Remount; `includeMods=true` mounts `Paks/mods` too (mods override originals), `false` = clean game (default) |
| `list_directory` | Folder tree like FModel (`Marvel/Content/...` or `/Game/...`) |
| `search_files` | Like Ctrl+Shift+F: all words must appear in the path, or `regex=true` |
| `package_info` | Exports + classes, hard dependencies, soft refs, which archive it came from |
| `get_properties` | FModel's JSON properties view; big results are saved to a file |
| `read_text` | .ini / .json / .txt etc. from the paks |
| `find_references` | Which packages in a folder import an asset (FModel can't do this) |
| `preview_texture` | Returns the texture as an image the client can look at |
| `export_assets` | `auto` (png / psk / psa / materials, JSON fallback), `json`, `raw` (.uasset/.uexp/.ubulk) |
| `export_folder` | Bulk export with `nameFilter` / `extensions` / `classFilter`, `dryRun`, `maxFiles` safety |

Exports keep the game layout (`Marvel\Content\Marvel\...`) under `OutputDirectory` from `config.json`, unless a
tool call passes `outputDir`.

## Requirements

- Windows, [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Git (the repo uses submodules)
- Optional: CMake + a C++ toolchain (e.g. Visual Studio Build Tools) to build `CUE4Parse-Natives.dll`, which
  CUE4Parse needs for ACL-compressed animations. Without CMake the native step is skipped (or set
  `CUE4PARSE_SKIP_NATIVE=1`); everything except animation decoding still works.

## Setup

### 1. Clone and build

```powershell
git clone --recursive https://github.com/Strnyy/rivals-asset-mcp.git
```

```powershell
dotnet publish rivals-asset-mcp\FModelMcp -c Release -o rivals-asset-mcp\bin
```

If you cloned without `--recursive`, run `git submodule update --init --recursive` first. If CMake is not on
`PATH` but comes with Visual Studio, prepend its folder, e.g.
`...\Microsoft Visual Studio\<ver>\BuildTools\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin`.

### 2. Configuration

Copy `config.example.json` to `config.json` (next to this README; it is git-ignored) and fill it in:

| Key | Meaning |
|---|---|
| `GameDirectory` | Game install folder (searched recursively for `.pak`/`.utoc`) |
| `Game` | CUE4Parse `EGame` name, `GAME_MarvelRivals` |
| `TexturePlatform` | `DesktopMobile` for PC |
| `AesKey` | Main AES key (hex, `0x...`) |
| `DynamicKeys` | Extra keys: pak GUID → AES key (usually empty) |
| `Mappings` | `.usmap` file (relative paths resolve against the config folder) |
| `OutputDirectory` | Default export folder |
| `OodleDll`, `ZlibDll` | Native decompression libraries (see below) |
| `Language` | Localization to load, or empty to skip |
| `LogDirectory` | Where warnings/errors are logged |

Optional keys: `IncludeMods` (default `false`) and `ModArchivePatterns` (default `*/Paks/mods/*`, `*/Paks/~mods/*`).

The server looks for `config.json` by walking up from the exe folder; you can also pass `--config <path>` or set
`FMODEL_MCP_CONFIG`.

**AES key.** The archives are encrypted. The key is not part of this repo and must never be committed. Use the
same key you would enter in FModel for the current game version; the modding community usually publishes it for
each patch (e.g. in FModel's own key lists or the game's modding Discord/wiki). The key changes with major
patches.

**Mappings (`.usmap`).** Marvel Rivals uses unversioned UE5 packages, so property parsing needs a mappings file
that matches the game build. Get it the same way you do for FModel (community-shared per patch, or generated with
a usmap dumper from your own installed game), put it in `mappings/` and point `Mappings` at it.

**Native DLLs.** Put `oodle-data-shared.dll` and `zlib-ng2.dll` in `native/`. FModel downloads them into its
`Output\.data` folder; you can copy them from there. If the configured files are missing, CUE4Parse tries to
download them itself. The DLLs are not redistributed here.

`mappings/`, `native/`, `logs/`, `bin/` and `config.json` are all git-ignored.

### 3. Register in Claude Code

```powershell
claude mcp add fmodel --scope user -- "C:\path\to\rivals-asset-mcp\bin\fmodel-mcp.exe"
```

With a config elsewhere:

```powershell
claude mcp add fmodel --scope user -- "C:\path\to\rivals-asset-mcp\bin\fmodel-mcp.exe" --config "C:\path\to\config.json"
```

Restart the Claude session after changing `config.json`. The server mounts the archives in the background on
start; `status` shows when it is ready.

## After a game update

1. Update the AES key and `.usmap` in `config.json` if they changed.
2. If parsing breaks, move CUE4Parse to a newer commit and rebuild:

```powershell
git -C CUE4Parse fetch; git -C CUE4Parse checkout <commit>; git submodule update --init --recursive
```

Then run the `dotnet publish` command again. Close MCP clients that use the server first (the running exe
locks `bin`).

## License

The code in this repository (the `FModelMcp/` project and docs) is under the [MIT License](LICENSE).

[CUE4Parse](https://github.com/FabianFG/CUE4Parse) is included as a git submodule and is a separate project
under its own license (Apache-2.0, see `CUE4Parse/LICENSE` and `CUE4Parse/NOTICE`), as are its own
dependencies. Marvel Rivals and its assets belong to their respective owners; this project is not affiliated
with or endorsed by them.
