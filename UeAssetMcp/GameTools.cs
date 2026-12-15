using System.ComponentModel;
using System.Text;
using CUE4Parse.UE4.Versions;
using CUE4Parse.UE4.VirtualFileSystem;
using ModelContextProtocol.Server;

namespace UeAssetMcp;

/// <summary>Tools for choosing and setting up games: profiles, detection, archives.</summary>
[McpServerToolType]
public static class GameTools
{
    internal static string Size(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{b / (1024.0 * 1024):F1} MB",
        _ => $"{b / (1024.0 * 1024 * 1024):F2} GB"
    };

    /// <summary>Describes a key setting without ever showing the key itself.</summary>
    internal static string DescribeKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "none";
        var v = value.Trim();
        if (v.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            var name = v[4..].Trim();
            return string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)) ? $"env:{name} (NOT SET)" : $"env:{name} (set)";
        }
        return "set in config";
    }

    [McpServerTool(Name = "list_games"), Description("Lists the game profiles from config.json (name, folder, UE version, whether a key and mappings are set; keys are never shown) and which one is open. Switch with open_game.")]
    public static string ListGames(ProviderService svc)
    {
        var profiles = svc.Config.Profiles;
        var sb = new StringBuilder();
        if (profiles.Count == 0)
            sb.AppendLine("No game profiles in config.json. Use detect_game on an install folder, then add a profile under \"Games\" (see config.example.json) or call open_game with a directory.");
        foreach (var (name, p) in profiles)
        {
            var dir = svc.Config.Resolve(p.GameDirectory);
            var active = name.Equals(svc.ProfileName, StringComparison.OrdinalIgnoreCase) ? "  <- open" : "";
            sb.AppendLine($"{name}{active}");
            sb.AppendLine($"  dir: {dir}{(dir is not null && Directory.Exists(dir) ? "" : "  (NOT FOUND)")}");
            sb.AppendLine($"  game: {p.Game} | key: {DescribeKey(p.AesKey)} | dynamic keys: {p.DynamicKeys?.Count ?? 0} | mappings: {(string.IsNullOrWhiteSpace(p.Mappings) ? "none" : Path.GetFileName(p.Mappings))} | mods mounted by default: {p.IncludeMods}");
        }
        if (svc.ProfileName is not null && !profiles.ContainsKey(svc.ProfileName))
            sb.AppendLine($"{svc.ProfileName}  <- open (opened by directory, not in config)");
        return sb.ToString();
    }

    [McpServerTool(Name = "open_game"), Description("Switches to another game without restarting: either a profile name from config.json (see list_games), or an install directory plus UE version. Keys are never passed in the chat: for an encrypted game opened by directory, put the key in an environment variable and pass its name in aesKeyEnv. Returns the new status.")]
    public static async Task<string> OpenGame(ProviderService svc,
        [Description("Profile name from config.json. Leave empty to open by directory.")] string? name = null,
        [Description("Game install folder (when not using a profile).")] string? directory = null,
        [Description("UE version or EGame: '5.3', 'GAME_UE5_3' or a game-specific name. detect_game suggests one.")] string? ueVersion = null,
        [Description(".usmap mappings file (needed for most UE5 games).")] string? mappings = null,
        [Description("Name of an environment variable holding the AES key (not the key itself).")] string? aesKeyEnv = null,
        [Description("Mount installed mods too.")] bool? includeMods = null)
    {
        string profileName;
        GameProfile profile;
        if (!string.IsNullOrWhiteSpace(name))
        {
            if (!svc.Config.Profiles.TryGetValue(name, out var p))
                return $"No game profile '{name}'. Configured: {string.Join(", ", svc.Config.Profiles.Keys)}.";
            profileName = svc.Config.Profiles.Keys.First(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
            profile = p.Clone();
        }
        else if (!string.IsNullOrWhiteSpace(directory))
        {
            if (!Directory.Exists(directory)) return $"Folder not found: {directory}";
            if (string.IsNullOrWhiteSpace(ueVersion))
                return "Pass ueVersion (e.g. '5.3' or an EGame name). Run detect_game on the folder for a suggestion.";
            profileName = "adhoc";
            profile = new GameProfile
            {
                GameDirectory = Path.GetFullPath(directory),
                Game = GameDetection.NormalizeGame(ueVersion),
                Mappings = mappings,
                AesKey = string.IsNullOrWhiteSpace(aesKeyEnv) ? null : "env:" + aesKeyEnv.Trim(),
            };
        }
        else return "Pass a profile name or a directory.";

        if (!string.IsNullOrWhiteSpace(ueVersion) && !string.IsNullOrWhiteSpace(name)) profile.Game = GameDetection.NormalizeGame(ueVersion);
        if (includeMods is not null) profile.IncludeMods = includeMods.Value;

        try { await svc.OpenAsync(profileName, profile); }
        catch { /* reported by status */ }
        return await Tools.Status(svc);
    }

    [McpServerTool(Name = "detect_game"), Description("Inspects an installed Unreal Engine game folder before opening it: finds .pak/.utoc archives and the project name, reads the engine version from the game executable when it is not hidden, suggests EGame values, and checks which archives are encrypted and which AES key GUIDs are needed. Read-only; it does not mount anything permanently.")]
    public static string DetectGame(
        [Description("Game install folder, e.g. C:\\Program Files (x86)\\Steam\\steamapps\\common\\SomeGame.")] string directory,
        [Description("Also open the archive headers to report encryption and needed keys.")] bool checkEncryption = true)
    {
        var r = GameDetection.Detect(directory);
        var sb = new StringBuilder();
        sb.AppendLine($"Folder: {r.Directory}");
        if (r.Archives.Count == 0)
            return sb.AppendLine("No .pak or .utoc archives found. Is this the game's install folder (not the launcher's)?").ToString();

        sb.AppendLine($"Archives: {r.Archives.Count(a => a.Extension == "pak")} .pak, {r.Archives.Count(a => a.Extension == "utoc")} .utoc (IoStore), {Size(r.Archives.Sum(a => a.Size))} total" +
                      (r.IgnoredArchives > 0 ? $" ({r.IgnoredArchives} .pak files outside Content/Paks ignored)" : ""));
        foreach (var f in r.PakFolders.Take(10)) sb.AppendLine($"  in {f}");
        sb.AppendLine($"Project: {r.ProjectName ?? "unknown (no <Project>/Content/Paks folder)"}");
        sb.AppendLine($"Executable: {(r.Executables.Count > 0 ? r.Executables[0] : "none found under Binaries")}");
        sb.AppendLine(r.EngineBranch is not null
            ? $"Engine branch: {r.EngineBranch}" + (r.EngineVersion is { } v ? $" -> UE {v.Major}.{v.Minor}" : "")
            : "Engine version: not readable from the executable (packed or protected). Check the game's community, the .usmap name, or try GAME_UE5_x values.");
        sb.AppendLine(r.SuggestedGames.Count > 0
            ? $"Suggested ueVersion / Game: {string.Join(", ", r.SuggestedGames)} (a game-specific entry beats the generic one)"
            : "Suggested Game: none found; pass the UE version, e.g. '5.3'.");
        if (r.MappingsFiles.Count > 0) sb.AppendLine($"Mappings found in the folder: {string.Join(", ", r.MappingsFiles.Select(Path.GetFileName))}");

        if (checkEncryption)
        {
            var game = r.SuggestedGames.FirstOrDefault() ?? (r.EngineVersion?.Major == 4 ? nameof(EGame.GAME_UE4_LATEST) : nameof(EGame.GAME_UE5_LATEST));
            try
            {
                using var provider = new FilteredFileProvider(r.Directory, new VersionContainer(Enum.Parse<EGame>(game)), null, []);
                provider.Initialize();
                var all = provider.UnloadedVfs.Concat(provider.MountedVfs).ToList();
                var encrypted = all.Where(IsEncrypted).ToList();
                sb.AppendLine($"Encryption (read with {game}): {encrypted.Count} of {all.Count} archives are encrypted.");
                if (encrypted.Count > 0)
                {
                    var guids = encrypted.GroupBy(v => v.EncryptionKeyGuid.ToString()).ToList();
                    foreach (var g in guids)
                        sb.AppendLine($"  key {(IsZeroGuid(g.Key) ? "main (AesKey)" : $"GUID {g.Key} (DynamicKeys)")}: {g.Count()} archives, e.g. {g.First().Name}");
                    sb.AppendLine("  You need these keys from your own copy of the game; this tool does not find or crack keys.");
                }
                else sb.AppendLine("  No key needed.");
            }
            catch (Exception e)
            {
                sb.AppendLine($"Encryption check failed with {game}: {e.Message}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Next: open_game with directory + ueVersion (+ mappings, + aesKeyEnv if encrypted), or add a profile to config.json.");
        return sb.ToString();
    }

    private static bool IsZeroGuid(string guid) => guid.Trim('0', '-', ' ').Length == 0;

    internal static bool IsEncrypted(IAesVfsReader v)
    {
        try { return v.IsEncrypted || v.EncryptedFileCount > 0; }
        catch { return false; }
    }

    [McpServerTool(Name = "list_archives"), Description("Lists the open game's archives (.pak/.utoc): mounted or locked (missing key), encrypted, key GUID, file count, size, priority, and which ones are mods (mounted or skipped).")]
    public static async Task<string> ListArchives(ProviderService svc,
        [Description("Only archives whose name contains this text.")] string? filter = null,
        [Description("Only archives that could not be mounted (missing key etc.).")] bool onlyLocked = false,
        [Description("Only mod archives.")] bool onlyMods = false,
        [Description("Max archives listed.")] int limit = 300)
    {
        var p = await svc.GetAsync();
        var rows = p.MountedVfs.Select(v => (v, mounted: true))
            .Concat(p.UnloadedVfs.Select(v => (v, mounted: false)))
            .Where(x => filter is null || x.v.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Where(x => !onlyLocked || !x.mounted)
            .Where(x => !onlyMods || svc.IsModArchive(x.v.Path))
            .OrderByDescending(x => x.v.ReadOrder).ThenBy(x => x.v.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"{rows.Count} archives (highest priority first; a file in a higher one overrides lower copies):");
        foreach (var (v, mounted) in rows.Take(limit))
        {
            var flags = new List<string> { mounted ? "mounted" : "LOCKED" };
            if (IsEncrypted(v)) flags.Add($"encrypted, key {(IsZeroGuid(v.EncryptionKeyGuid.ToString()) ? "main" : v.EncryptionKeyGuid.ToString())}");
            if (svc.IsModArchive(v.Path)) flags.Add("MOD");
            sb.AppendLine($"  {v.Name}  {v.FileCount} files  {Size(v.Length)}  order {v.ReadOrder}  [{string.Join(", ", flags)}]");
        }
        if (rows.Count > limit) sb.AppendLine($"  ... {rows.Count - limit} more");
        if (!onlyLocked && svc.SkippedModArchives.Count > 0 && (filter is null || svc.SkippedModArchives.Any(s => s.Contains(filter, StringComparison.OrdinalIgnoreCase))))
            sb.AppendLine($"Not mounted because mods are excluded ({svc.SkippedModArchives.Count}): {string.Join(", ", svc.SkippedModArchives.Take(30))}{(svc.SkippedModArchives.Count > 30 ? ", ..." : "")}");
        return sb.ToString();
    }
}
