using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.VirtualFileSystem;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Textures;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SkiaSharp;

namespace UeAssetMcp;

[McpServerToolType]
public static class Tools
{
    private static string Size(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:F1} KB",
        _ => $"{b / (1024.0 * 1024):F1} MB"
    };

    private static string OutDir(ProviderService svc, string? outputDir)
        => Path.GetFullPath(string.IsNullOrWhiteSpace(outputDir) ? svc.Config.Resolve(svc.Config.OutputDirectory)! : outputDir);

    // ------------------------------------------------------------------ status

    [McpServerTool(Name = "status"), Description("Shows whether the open game's archives are mounted: game profile, archive counts, archives still locked (missing AES keys), file count, mappings, output folder. The first call after start waits for mounting (can take ~30 s).")]
    public static async Task<string> Status(ProviderService svc)
    {
        var sb = new StringBuilder();
        var cfg = svc.Config;
        try
        {
            var p = await svc.GetAsync();
            sb.AppendLine($"State: {svc.State} (mounted in {svc.InitDuration.TotalSeconds:F1}s)");
            sb.AppendLine($"Game profile: {svc.ProfileName} | {svc.Profile.Game} | project: {p.ProjectName} | dir: {cfg.Resolve(svc.Profile.GameDirectory)}");
            sb.AppendLine(svc.IncludeMods ? "Mods: INCLUDED (installed mods override game files)" : $"Mods: excluded ({svc.SkippedModArchives.Count} mod archives skipped; reload with includeMods=true to see them)");
            sb.AppendLine($"Archives mounted: {p.MountedVfs.Count}, not mounted (missing key or unreadable): {p.UnloadedVfs.Count}");
            foreach (var v in p.UnloadedVfs.Take(20))
                sb.AppendLine($"  not mounted: {v.Name} (key guid {v.EncryptionKeyGuid})");
            sb.AppendLine($"Files: {svc.Index?.FileCount ?? p.Files.Count} packages/files (payload .uexp/.ubulk not counted); {svc.Index?.Shadowed.Count ?? 0} paths exist in more than one archive (game patches, or your mods when included)");
            sb.AppendLine($"Mappings: {(p.MappingsContainer is null ? "none" : cfg.Resolve(svc.Profile.Mappings))}");
            sb.AppendLine($"Default output: {OutDir(svc, null)}");
        }
        catch (Exception e)
        {
            sb.AppendLine($"State: {svc.State}" + (svc.ProfileName is null ? "" : $" (game profile '{svc.ProfileName}')"));
            sb.AppendLine("Not ready: " + (svc.InitError ?? e.Message));
            sb.AppendLine("Tip: list_games shows configured games, detect_game helps set up a new one.");
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "reload"), Description("Remounts the game archives, e.g. after a game update or a new mod build. includeMods=true also mounts installed mods (archives matching the profile's ModArchivePatterns, e.g. Paks/mods), so their files override the originals like in game; false shows the clean game (default). Edits to config.json need a server restart; to switch games use open_game.")]
    public static async Task<string> Reload(ProviderService svc,
        [Description("true: mount installed mods too; false: clean game only; omit: keep current setting.")] bool? includeMods = null)
    {
        await svc.ReloadAsync(includeMods);
        return await Status(svc);
    }

    // ------------------------------------------------------------------ browsing

    [McpServerTool(Name = "list_directory"), Description("Lists sub-folders (with file counts) and files of a folder in the mounted game, like FModel's folder tree. Paths look like '<Project>/Content/Characters/Hero'; '/Game/...' also works. Empty path = root.")]
    public static async Task<string> ListDirectory(ProviderService svc,
        [Description("Folder path; empty for root.")] string? path = null,
        [Description("Include files (true) or folders only (false).")] bool includeFiles = true,
        [Description("Skip this many entries (paging).")] int offset = 0,
        [Description("Max entries to return.")] int limit = 300)
    {
        var p = await svc.GetAsync();
        var dir = ProviderService.NormalizeDir(p, path);
        if (svc.Index is null || !svc.Index.Nodes.TryGetValue(dir, out var node))
            return $"Folder not found: '{dir}'. Use list_directory on its parent or search_files.";

        var lines = new List<string>();
        foreach (var d in node.Dirs)
        {
            var full = dir.Length == 0 ? d : dir + "/" + d;
            lines.Add($"[dir]  {d}/  ({svc.Index.Nodes[full].TotalFiles} files)");
        }
        if (includeFiles)
            foreach (var f in node.Files)
                lines.Add($"       {f.Name}  {Size(f.Size)}{svc.Index.OverrideNote(f)}");

        var sb = new StringBuilder();
        sb.AppendLine($"{(dir.Length == 0 ? "<root>" : dir)}: {node.Dirs.Count} folders, {node.Files.Count} files ({node.TotalFiles} total under it)");
        foreach (var l in lines.Skip(offset).Take(limit)) sb.AppendLine(l);
        if (lines.Count > offset + limit) sb.AppendLine($"... {lines.Count - offset - limit} more (use offset={offset + limit})");
        return sb.ToString();
    }

    [McpServerTool(Name = "search_files"), Description("Searches game file paths, like FModel's Ctrl+Shift+F. Space-separated words must all appear in the path (case-insensitive), or use regex=true. Can be limited to a folder and to extensions.")]
    public static async Task<string> SearchFiles(ProviderService svc,
        [Description("Words that must all appear in the path, e.g. 'Hero Animations', or a regex if regex=true.")] string query,
        [Description("Treat query as a .NET regular expression.")] bool regex = false,
        [Description("Only search under this folder.")] string? folder = null,
        [Description("Only these extensions, e.g. ['uasset','wem'].")] string[]? extensions = null,
        [Description("Max results.")] int limit = 200)
    {
        var p = await svc.GetAsync();
        var dir = ProviderService.NormalizeDir(p, folder);
        IEnumerable<GameFile> files = dir.Length == 0 ? svc.Index!.FilesUnder("", true) : svc.Index!.FilesUnder(dir, true);
        if (extensions is { Length: > 0 })
        {
            var set = extensions.Select(e => e.TrimStart('.')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            files = files.Where(f => set.Contains(f.Extension));
        }

        Func<string, bool> match;
        if (regex)
        {
            var rx = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            match = rx.IsMatch;
        }
        else
        {
            var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            match = s => terms.All(t => s.Contains(t, StringComparison.OrdinalIgnoreCase));
        }

        var hits = files.Where(f => match(f.Path)).Take(limit + 1).ToList();
        var sb = new StringBuilder();
        sb.AppendLine(hits.Count > limit ? $"First {limit} matches (more exist; narrow the query or raise limit):" : $"{hits.Count} matches:");
        foreach (var f in hits.Take(limit).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
            sb.AppendLine($"{f.Path}  {Size(f.Size)}{svc.Index.OverrideNote(f)}");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ inspecting

    [McpServerTool(Name = "package_info"), Description("Summary of one asset package: its exports (name + class), hard dependencies (imported packages) and soft references. Cheaper than get_properties for finding out what an asset is and what it uses.")]
    public static async Task<string> PackageInfo(ProviderService svc,
        [Description("Asset path: '<Project>/Content/.../X.uasset', '/Game/.../X' or an object path '/Game/.../X.X'.")] string path)
    {
        var p = await svc.GetAsync();
        var file = ProviderService.ResolveFile(p, path);
        var sb = new StringBuilder();
        sb.AppendLine($"File: {file.Path}  {Size(file.Size)}");
        sb.AppendLine($"Archive: {DirIndex.ArchiveOf(file)}");
        if (svc.Index!.Shadowed.TryGetValue(file.Path, out var lower)) sb.AppendLine($"Overrides the copy in: {string.Join(", ", lower.Select(DirIndex.ArchiveOf))}");
        if (!file.IsUePackage) return sb.AppendLine("Not a package (use read_text or export_assets with mode raw).").ToString();

        var pkg = await p.LoadPackageAsync(file);
        var pkgName = ProviderService.ToPackageName(p, file);
        sb.AppendLine($"Package: {pkgName}  ({pkg.GetType().Name}, flags {pkg.Summary.PackageFlags})");
        sb.AppendLine($"Exports ({pkg.ExportsLazy.Length}):");
        for (var i = 0; i < pkg.ExportsLazy.Length; i++)
        {
            try
            {
                var e = pkg.ExportsLazy[i].Value;
                var outer = e.Outer is not null && e.Outer.Name.Text != pkg.Name ? $" (outer {e.Outer.Name.Text})" : "";
                sb.AppendLine($"  [{i}] {e.Name} : {e.ExportType}{outer}");
            }
            catch (Exception ex) { sb.AppendLine($"  [{i}] <failed to read: {ex.Message}>"); }
        }

        var deps = ProviderService.GetDependencies(p, pkg);
        sb.AppendLine($"Hard dependencies ({deps.Count}):");
        foreach (var d in deps.Order(StringComparer.OrdinalIgnoreCase)) sb.AppendLine("  " + d);

        var soft = ProviderService.GetSoftReferences(pkg, pkgName).Except(deps, StringComparer.OrdinalIgnoreCase).ToList();
        if (soft.Count > 0)
        {
            sb.AppendLine($"Other /Path names in name map (soft refs etc., {soft.Count}):");
            foreach (var s in soft.Order(StringComparer.OrdinalIgnoreCase).Take(200)) sb.AppendLine("  " + s);
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "get_properties"), Description("Returns an asset's properties as JSON, exactly like FModel's properties view / 'Save Properties (.json)'. Large results are cut at maxChars and the full JSON is saved to a file whose path is returned.")]
    public static async Task<string> GetProperties(ProviderService svc,
        [Description("Asset path or object path.")] string path,
        [Description("Only this export (by name), e.g. 'Default__BP_X_C'. Empty = all exports.")] string? exportName = null,
        [Description("Max characters returned inline.")] int maxChars = 40000,
        [Description("Also save the full JSON to the output folder.")] bool saveToFile = false,
        [Description("Output folder override.")] string? outputDir = null)
    {
        var p = await svc.GetAsync();
        var file = ProviderService.ResolveFile(p, path);
        var pkg = await p.LoadPackageAsync(file);

        IEnumerable<UObject> exports;
        if (!string.IsNullOrWhiteSpace(exportName))
        {
            var e = pkg.GetExportOrNull(exportName, StringComparison.OrdinalIgnoreCase)
                    ?? throw new KeyNotFoundException($"Export '{exportName}' not found. Exports: {string.Join(", ", pkg.GetExports().Select(x => x.Name))}");
            exports = [e];
        }
        else exports = pkg.GetExports();

        var json = Exporting.SerializeExports(exports);
        string? saved = null;
        if (saveToFile || json.Length > maxChars)
        {
            saved = Path.Combine(OutDir(svc, outputDir), file.PathWithoutExtension.Replace('/', Path.DirectorySeparatorChar) + (string.IsNullOrWhiteSpace(exportName) ? "" : "." + exportName) + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
            await File.WriteAllTextAsync(saved, json);
        }

        if (json.Length <= maxChars)
            return saved is null ? json : $"// saved to {saved}\n{json}";
        return $"// {json.Length} chars, showing first {maxChars}. Full JSON saved to: {saved}\n// Tip: pass exportName to get one export, or read the saved file in parts.\n{json[..maxChars]}\n// ... truncated";
    }

    [McpServerTool(Name = "read_text"), Description("Reads a non-package text file from the game archives (.ini, .json, .txt, .uplugin, .uproject, .csv, .lua, ...).")]
    public static async Task<string> ReadText(ProviderService svc,
        [Description("File path.")] string path,
        [Description("Start at this character.")] int offset = 0,
        [Description("Max characters.")] int maxChars = 60000)
    {
        var p = await svc.GetAsync();
        var file = ProviderService.ResolveFile(p, path);
        if (file.IsUePackage) return "This is an asset package; use get_properties or package_info.";
        var bytes = await file.ReadAsync();
        var text = Encoding.UTF8.GetString(bytes);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (offset >= text.Length) return $"(offset past end; length {text.Length})";
        var part = text.Substring(offset, Math.Min(maxChars, text.Length - offset));
        return offset + part.Length < text.Length ? part + $"\n// ... {text.Length - offset - part.Length} more chars (offset={offset + part.Length})" : part;
    }

    [McpServerTool(Name = "find_references"), Description("Finds which packages in a folder reference a given asset (hard imports, plus soft /Game paths in name maps). FModel has no such view; scanning is done per package header, so keep the folder reasonably small (one character folder is fine).")]
    public static async Task<string> FindReferences(ProviderService svc,
        [Description("The asset to look for (path or object path).")] string target,
        [Description("Folder to scan, e.g. '<Project>/Content/Characters/Hero'.")] string folder,
        [Description("Also match soft references (name-map strings).")] bool includeSoft = true,
        [Description("Stop after scanning this many packages.")] int maxScan = 30000,
        CancellationToken ct = default)
    {
        var p = await svc.GetAsync();
        var targetFile = ProviderService.ResolveFile(p, target);
        var targetName = ProviderService.ToPackageName(p, targetFile);
        var targetId = FPackageId.FromName(targetName);
        var dir = ProviderService.NormalizeDir(p, folder);
        var files = svc.Index!.FilesUnder(dir, true).Where(f => f.IsUePackage).Take(maxScan).ToList();

        var hard = new System.Collections.Concurrent.ConcurrentBag<string>();
        var soft = new System.Collections.Concurrent.ConcurrentBag<string>();
        var errors = 0;
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ct }, async (f, _) =>
        {
            if (f == targetFile) return;
            try
            {
                var pkg = await p.LoadPackageAsync(f).ConfigureAwait(false);
                var isHard = pkg switch
                {
                    IoPackage io => ProviderService.GetImportedPackageIds(io)?.Contains(targetId)
                                    ?? ProviderService.GetDependencies(p, io).Contains(targetName, StringComparer.OrdinalIgnoreCase),
                    _ => ProviderService.GetDependencies(p, pkg).Contains(targetName, StringComparer.OrdinalIgnoreCase)
                };
                if (isHard) hard.Add(f.Path);
                else if (includeSoft && pkg.NameMap.Any(n => n.Name is { } s && (s.Equals(targetName, StringComparison.OrdinalIgnoreCase) || s.StartsWith(targetName + ".", StringComparison.OrdinalIgnoreCase))))
                    soft.Add(f.Path);
            }
            catch { Interlocked.Increment(ref errors); }
        });

        var sb = new StringBuilder();
        sb.AppendLine($"Target: {targetName}; scanned {files.Count} packages under '{dir}' ({errors} unreadable).");
        sb.AppendLine($"Hard references ({hard.Count}):");
        foreach (var h in hard.Order(StringComparer.OrdinalIgnoreCase)) sb.AppendLine("  " + h);
        if (includeSoft)
        {
            sb.AppendLine($"Soft references ({soft.Count}):");
            foreach (var s in soft.Order(StringComparer.OrdinalIgnoreCase)) sb.AppendLine("  " + s);
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ textures

    [McpServerTool(Name = "preview_texture"), Description("Decodes a texture asset and returns it as an image you can look at (downscaled). Use export_assets to save full-size files.")]
    public static async Task<CallToolResult> PreviewTexture(ProviderService svc,
        [Description("Texture asset path.")] string path,
        [Description("Longest side in pixels of the returned image.")] int maxSize = 512)
    {
        var p = await svc.GetAsync();
        var file = ProviderService.ResolveFile(p, path);
        var pkg = await p.LoadPackageAsync(file);
        var tex = pkg.GetExports().OfType<UTexture>().FirstOrDefault()
                  ?? throw new InvalidOperationException($"No texture export in {file.Path}. Exports: {string.Join(", ", pkg.GetExports().Select(e => $"{e.Name}:{e.ExportType}"))}");

        var options = new ExportOptions(texturePlatform: Enum.Parse<ETexturePlatform>(svc.Profile.TexturePlatform, true));
        var decoded = tex.Decode(Math.Max(maxSize, 64), options) ?? throw new InvalidOperationException("Texture could not be decoded.");
        using var bmp = decoded.ToSkBitmap();
        var scale = Math.Min(1.0, (double) maxSize / Math.Max(bmp.Width, bmp.Height));
        using var resized = scale < 1.0
            ? bmp.Resize(new SKImageInfo(Math.Max(1, (int) (bmp.Width * scale)), Math.Max(1, (int) (bmp.Height * scale))), SKFilterQuality.High)
            : bmp.Copy();
        using var img = SKImage.FromBitmap(resized);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);

        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = $"{file.Path}: {tex.ExportType} {decoded.Width}x{decoded.Height} decoded (format {tex.Format}), shown at {resized.Width}x{resized.Height}" },
                ImageContentBlock.FromBytes(data.ToArray(), "image/png")
            ]
        };
    }

    // ------------------------------------------------------------------ exporting

    [McpServerTool(Name = "export_assets"), Description("Exports specific assets to disk like FModel. mode 'auto' converts what it can (textures -> png, skeletal/static meshes -> psk/gltf, animations -> psa, materials, skeletons) and falls back to JSON properties; 'json' saves properties; 'raw' saves the .uasset/.uexp/.ubulk (or wem/bnk/ini) as-is. Output keeps the game folder layout (<Project>/Content/...).")]
    public static async Task<string> ExportAssets(ProviderService svc,
        [Description("Asset paths (or object paths).")] string[] paths,
        [Description("Any of: auto, json, raw. Default ['auto'].")] string[]? modes = null,
        [Description("Mesh/animation format: psk (ActorX psk/psa, default), gltf, uemodel, usd.")] string? meshFormat = null,
        [Description("Texture format: png (default), tga, jpeg, webp.")] string? textureFormat = null,
        [Description("Only convert exports whose class contains one of these, e.g. ['Texture2D'].")] string[]? classFilter = null,
        [Description("Also export materials (and their textures) used by meshes.")] bool exportMaterials = true,
        [Description("Output folder; default from config.json.")] string? outputDir = null,
        CancellationToken ct = default)
    {
        var p = await svc.GetAsync();
        var files = new List<GameFile>();
        var missing = new List<string>();
        foreach (var path in paths)
        {
            if (ProviderService.TryResolveFile(p, path, out var f)) files.Add(f);
            else missing.Add(path);
        }
        var (a, j, r) = ExportRequest.ParseModes(modes);
        var req = new ExportRequest
        {
            Auto = a, Json = j, Raw = r,
            ClassFilter = classFilter,
            MeshFormat = ExportRequest.ParseMeshFormat(meshFormat),
            TextureFormat = ExportRequest.ParseTextureFormat(textureFormat),
            ExportMaterials = exportMaterials,
            TexturePlatform = Enum.Parse<ETexturePlatform>(svc.Profile.TexturePlatform, true),
            OutputDirectory = OutDir(svc, outputDir)
        };
        var report = await Exporting.ExportAsync(p, files.Distinct().ToList(), req, ct);
        var text = report.ToText();
        if (missing.Count > 0) text = $"Not found: {string.Join(", ", missing)}\n" + text;
        return text;
    }

    [McpServerTool(Name = "export_folder"), Description("Bulk-exports a folder (recursively by default), like FModel's folder 'Export' menu, but restricted with filters so it never pulls in unrelated assets. Same modes as export_assets. Example: folder '<Project>/Content/Characters/Hero', nameFilter 'Animations', classFilter ['AnimSequence'].")]
    public static async Task<string> ExportFolder(ProviderService svc,
        [Description("Folder path.")] string folder,
        [Description("Any of: auto, json, raw. Default ['auto'].")] string[]? modes = null,
        [Description("Include sub-folders.")] bool recursive = true,
        [Description("Space-separated words that must all appear in the file path.")] string? nameFilter = null,
        [Description("Only files with these extensions, e.g. ['uasset'].")] string[]? extensions = null,
        [Description("Only convert exports whose class contains one of these, e.g. ['SkeletalMesh','Texture2D','AnimSequence'].")] string[]? classFilter = null,
        [Description("Mesh/animation format: psk (default), gltf, uemodel, usd.")] string? meshFormat = null,
        [Description("Texture format: png (default), tga, jpeg, webp.")] string? textureFormat = null,
        [Description("Also export materials used by meshes.")] bool exportMaterials = true,
        [Description("Refuse if more files than this match (safety).")] int maxFiles = 5000,
        [Description("Only list what would be exported.")] bool dryRun = false,
        [Description("Output folder; default from config.json.")] string? outputDir = null,
        CancellationToken ct = default)
    {
        var p = await svc.GetAsync();
        var dir = ProviderService.NormalizeDir(p, folder);
        if (!svc.Index!.Nodes.ContainsKey(dir)) return $"Folder not found: '{dir}'.";

        IEnumerable<GameFile> q = svc.Index.FilesUnder(dir, recursive);
        if (!string.IsNullOrWhiteSpace(nameFilter))
        {
            var terms = nameFilter.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            q = q.Where(f => terms.All(t => f.Path.Contains(t, StringComparison.OrdinalIgnoreCase)));
        }
        if (extensions is { Length: > 0 })
        {
            var set = extensions.Select(e => e.TrimStart('.')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            q = q.Where(f => set.Contains(f.Extension));
        }
        var files = q.ToList();

        if (dryRun)
        {
            var byExt = string.Join(", ", files.GroupBy(f => f.Extension, StringComparer.OrdinalIgnoreCase).Select(g => $"{g.Count()} .{g.Key}"));
            var sb = new StringBuilder($"{files.Count} files would be processed ({byExt}):\n");
            foreach (var f in files.Take(200)) sb.AppendLine("  " + f.Path);
            if (files.Count > 200) sb.AppendLine($"  ... and {files.Count - 200} more");
            return sb.ToString();
        }
        if (files.Count > maxFiles)
            return $"{files.Count} files match, more than maxFiles={maxFiles}. Narrow with nameFilter/extensions/classFilter or raise maxFiles.";

        var (a, j, r) = ExportRequest.ParseModes(modes);
        var req = new ExportRequest
        {
            Auto = a, Json = j, Raw = r,
            ClassFilter = classFilter,
            MeshFormat = ExportRequest.ParseMeshFormat(meshFormat),
            TextureFormat = ExportRequest.ParseTextureFormat(textureFormat),
            ExportMaterials = exportMaterials,
            TexturePlatform = Enum.Parse<ETexturePlatform>(svc.Profile.TexturePlatform, true),
            OutputDirectory = OutDir(svc, outputDir)
        };
        var report = await Exporting.ExportAsync(p, files, req, ct);
        return report.ToText();
    }
}



