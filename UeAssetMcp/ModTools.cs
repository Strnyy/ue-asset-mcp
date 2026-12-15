using System.ComponentModel;
using System.Text;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.VirtualFileSystem;
using ModelContextProtocol.Server;

namespace UeAssetMcp;

/// <summary>Tools for mod authors: what mods change, where they collide, and how an asset differs.</summary>
[McpServerToolType]
public static class ModTools
{
    // payloads belong to their .uasset; "/chunknames", "/patched_files" etc. are packer metadata, not game files
    private static bool IsPayload(string path)
        => path.StartsWith('/') || path.EndsWith(".uexp", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ubulk", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".uptnl", StringComparison.OrdinalIgnoreCase);

    /// <summary>Mounts mods if they are excluded; returns a note when it did.</summary>
    private static async Task<(DefaultFileProvider provider, string? note)> WithModsAsync(ProviderService svc)
    {
        var p = await svc.GetAsync();
        if (svc.IncludeMods) return (p, null);
        p = await svc.ReloadAsync(includeMods: true);
        return (p, "Mods were excluded, so they were mounted now (includeMods=true). Use reload includeMods=false for the clean game again.");
    }

    [McpServerTool(Name = "mod_overrides"), Description("Shows what installed mods change: for each mod archive, which game files it overrides and which files are new, and every CONFLICT where two or more mods ship the same file (only the highest-priority one is used in game). Mounts mods if they are excluded. Use it when a mod 'does nothing' or two skins break each other.")]
    public static async Task<string> ModOverrides(ProviderService svc,
        [Description("Only mod archives whose name contains this text.")] string? mod = null,
        [Description("List the overridden/new files per mod (false: counts only).")] bool listFiles = true,
        [Description("Max files listed per mod.")] int maxFilesPerMod = 40)
    {
        var (p, note) = await WithModsAsync(svc);
        var mounted = p.MountedVfs.ToList();
        var mods = mounted.Where(v => svc.IsModArchive(v.Path)).OrderByDescending(v => v.ReadOrder).ToList();
        var baseArchives = mounted.Where(v => !svc.IsModArchive(v.Path)).ToList();

        var sb = new StringBuilder();
        if (note is not null) sb.AppendLine(note);
        var locked = p.UnloadedVfs.Where(v => svc.IsModArchive(v.Path)).ToList();
        if (locked.Count > 0) sb.AppendLine($"Mod archives that could not be mounted (wrong key or format): {string.Join(", ", locked.Select(v => v.Name))}");
        if (mods.Count == 0)
            return sb.AppendLine($"No mounted mod archives. Patterns: {string.Join(", ", svc.Profile.ModArchivePatterns)}").ToString();

        // which mods ship each path
        var owners = new Dictionary<string, List<IVfsReader>>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in mods)
            foreach (var path in m.Files.Keys)
            {
                if (IsPayload(path)) continue;
                if (!owners.TryGetValue(path, out var list)) owners[path] = list = [];
                list.Add(m);
            }

        bool InBase(string path) => baseArchives.Any(b => b.Files.ContainsKey(path));
        string Winner(string path) => p.Files.TryGetValue(path, out var f) && f is VfsEntry ve ? ve.Vfs.Name : "?";

        var shown = mods.Where(m => mod is null || m.Name.Contains(mod, StringComparison.OrdinalIgnoreCase))
            .Where(m => m.Files.Keys.Any(k => !IsPayload(k))).ToList();
        var empty = mods.Count(m => !m.Files.Keys.Any(k => !IsPayload(k)));
        sb.AppendLine($"{mods.Count} mod archives mounted (highest priority first){(mod is null ? "" : $", showing those matching '{mod}'")}" +
                      (empty > 0 ? $"; {empty} contain no files of their own (IoStore .pak companions) and are not listed" : "") + ":");
        foreach (var m in shown)
        {
            var files = m.Files.Keys.Where(k => !IsPayload(k)).Order(StringComparer.OrdinalIgnoreCase).ToList();
            var overrides = files.Where(InBase).ToList();
            var added = files.Where(f => !InBase(f)).ToList();
            var lost = files.Where(f => owners[f].Count > 1 && !Winner(f).Equals(m.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            sb.AppendLine();
            sb.AppendLine($"[{m.Name}]  order {m.ReadOrder}: {overrides.Count} overrides, {added.Count} new files{(lost.Count > 0 ? $", {lost.Count} LOST to other mods" : "")}");
            if (!listFiles) continue;
            foreach (var f in overrides.Take(maxFilesPerMod)) sb.AppendLine($"  override  {f}");
            if (overrides.Count > maxFilesPerMod) sb.AppendLine($"  ... {overrides.Count - maxFilesPerMod} more overrides");
            foreach (var f in added.Take(maxFilesPerMod)) sb.AppendLine($"  new       {f}");
            if (added.Count > maxFilesPerMod) sb.AppendLine($"  ... {added.Count - maxFilesPerMod} more new files");
        }

        var conflicts = owners.Where(kv => kv.Value.Count > 1)
            .Where(kv => mod is null || kv.Value.Any(v => v.Name.Contains(mod, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList();
        sb.AppendLine();
        sb.AppendLine(conflicts.Count == 0 ? "Conflicts: none (no file is shipped by two mods)." : $"CONFLICTS ({conflicts.Count} files shipped by several mods; the game uses the winner):");
        var ambiguous = 0;
        foreach (var (path, list) in conflicts.Take(200))
        {
            var winner = Winner(path);
            var tie = list.Select(v => v.ReadOrder).Distinct().Count() == 1;
            if (tie) ambiguous++;
            sb.AppendLine($"  {path}\n     winner {winner}{(tie ? " (same priority: decided by load order, may differ in game)" : "")}; also in {string.Join(", ", list.Select(v => v.Name).Where(n => !n.Equals(winner, StringComparison.OrdinalIgnoreCase)))}");
        }
        if (conflicts.Count > 200) sb.AppendLine($"  ... {conflicts.Count - 200} more");
        if (conflicts.Count > 0)
            sb.AppendLine(ambiguous > 0
                ? "Tip: mods with the same priority suffix (_9999999_P) collide unpredictably; give the one that should win a higher number, or merge the mods."
                : "Tip: give the mod that should win a higher _N_P priority number, or merge the mods.");
        return sb.ToString();
    }

    private sealed record Side(string Label, string Json);

    private static async Task<Side> LoadSideAsync(ProviderService svc, DefaultFileProvider p, string spec, string? archive, string? exportName, int copyIndex)
    {
        if (spec.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && File.Exists(spec))
            return new Side($"file {spec}", await File.ReadAllTextAsync(spec));

        var file = ProviderService.ResolveFile(p, spec);
        p.Files.TryGetValues(file.Path, out var copies);
        GameFile chosen;
        if (!string.IsNullOrWhiteSpace(archive))
            chosen = copies.FirstOrDefault(c => c is VfsEntry ve && ve.Vfs.Name.Contains(archive, StringComparison.OrdinalIgnoreCase))
                     ?? throw new KeyNotFoundException($"{file.Path} is not in an archive matching '{archive}'. Copies: {string.Join(", ", copies.Select(DirIndex.ArchiveOf))}");
        else
        {
            if (copyIndex >= copies.Count)
                throw new InvalidOperationException($"{file.Path} exists in only one archive ({DirIndex.ArchiveOf(copies[0])}), so there is nothing to compare it with. " +
                                                    (svc.IncludeMods ? "Pass right= another asset or a saved .json." : "Mods are excluded; diff_asset mounts them when comparing a mod's copy, or pass right= another asset."));
            chosen = copies[copyIndex];
        }

        if (!chosen.IsUePackage) throw new InvalidOperationException($"{chosen.Path} is not an asset package.");
        var pkg = await p.LoadPackageAsync(chosen);
        IEnumerable<UObject> exports = pkg.GetExports();
        if (!string.IsNullOrWhiteSpace(exportName))
            exports = [pkg.GetExportOrNull(exportName, StringComparison.OrdinalIgnoreCase) ?? throw new KeyNotFoundException($"Export '{exportName}' not in {chosen.Path} ({DirIndex.ArchiveOf(chosen)}).")];
        return new Side($"{chosen.Path} in {DirIndex.ArchiveOf(chosen)}", Exporting.SerializeExports(exports));
    }

    [McpServerTool(Name = "diff_asset"), Description("Compares an asset's properties and lists what changed (added, removed, changed values). Without 'right' it compares the copy the game uses (e.g. a mod's) with the next lower copy (e.g. the original), mounting mods if needed. 'right' can be another asset, or a .json file saved earlier with get_properties(saveToFile=true), which is how to see what a game patch changed.")]
    public static async Task<string> DiffAsset(ProviderService svc,
        [Description("Asset path (or a saved .json file).")] string left,
        [Description("Second asset path or saved .json. Empty: the next lower copy of 'left' (mod vs original).")] string? right = null,
        [Description("Take 'left' from the archive whose name contains this (e.g. a mod pak name).")] string? leftArchive = null,
        [Description("Take 'right' from the archive whose name contains this.")] string? rightArchive = null,
        [Description("Compare only this export.")] string? exportName = null,
        [Description("Max changes listed.")] int maxChanges = 300)
    {
        DefaultFileProvider p;
        string? note = null;
        if (string.IsNullOrWhiteSpace(right) && string.IsNullOrWhiteSpace(rightArchive)) (p, note) = await WithModsAsync(svc);
        else p = await svc.GetAsync();

        var a = await LoadSideAsync(svc, p, left, leftArchive, exportName, 0);
        Side b;
        if (string.IsNullOrWhiteSpace(right)) b = await LoadSideAsync(svc, p, left, rightArchive, exportName, 1);
        else b = await LoadSideAsync(svc, p, right, rightArchive, exportName, 0);

        var changes = JsonDiff.Diff(b.Json, a.Json, maxChanges, out var total);
        var sb = new StringBuilder();
        if (note is not null) sb.AppendLine(note);
        sb.AppendLine($"Base:     {b.Label}");
        sb.AppendLine($"Compared: {a.Label}");
        if (total == 0) return sb.AppendLine("No differences in properties.").ToString();
        sb.AppendLine($"{total} differences{(total > changes.Count ? $" (first {changes.Count})" : "")}; + added, - removed, ~ changed (base -> compared):");
        foreach (var c in changes) sb.AppendLine("  " + c);
        return sb.ToString();
    }
}
