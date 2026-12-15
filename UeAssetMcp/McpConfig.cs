using Newtonsoft.Json;

namespace UeAssetMcp;

/// <summary>How to open one game: where it is installed, which UE version it uses, keys and mappings.</summary>
public sealed class GameProfile
{
    /// <summary>Game install folder (searched recursively for .pak/.utoc), like FModel's game directory.</summary>
    public string GameDirectory { get; set; } = "";

    /// <summary>CUE4Parse EGame name, e.g. GAME_UE5_3, or a game-specific one such as GAME_MarvelRivals.</summary>
    public string Game { get; set; } = "GAME_UE5_3";

    /// <summary>Texture platform (ETexturePlatform name). DesktopMobile for PC games.</summary>
    public string TexturePlatform { get; set; } = "DesktopMobile";

    /// <summary>Main AES key (hex, with or without 0x), or "env:VAR" to read it from an environment variable. Empty if the game is not encrypted.</summary>
    public string? AesKey { get; set; }

    /// <summary>Extra keys: pak GUID (32 hex chars) -> AES key (or "env:VAR").</summary>
    public Dictionary<string, string>? DynamicKeys { get; set; }

    /// <summary>.usmap mappings file (needed for unversioned UE5 games).</summary>
    public string? Mappings { get; set; }

    /// <summary>Localization language to load (ELanguage name), or null/"" to skip.</summary>
    public string? Language { get; set; } = "English";

    /// <summary>Mount archives matching ModArchivePatterns too (installed mods). Can be switched with the reload tool.</summary>
    public bool IncludeMods { get; set; }

    /// <summary>Wildcard patterns (full archive path) that count as mods.</summary>
    public string[] ModArchivePatterns { get; set; } = ["*/Paks/mods/*", "*/Paks/~mods/*", "*/LogicMods/*"];

    public GameProfile Clone() => (GameProfile) MemberwiseClone();
}

/// <summary>
/// Settings read from config.json. Relative paths are resolved against the config file's folder.
/// Either list several games under "Games" (+ "DefaultGame"), or put one game's settings at the top level
/// (the original single-game layout, still supported).
/// </summary>
public sealed class McpConfig
{
    // ---- single-game layout (kept for existing configs) ----
    public string GameDirectory { get; set; } = "";
    public string Game { get; set; } = "GAME_UE5_3";
    public string TexturePlatform { get; set; } = "DesktopMobile";
    public string? AesKey { get; set; }
    public Dictionary<string, string>? DynamicKeys { get; set; }
    public string? Mappings { get; set; }
    public string? Language { get; set; } = "English";
    public bool IncludeMods { get; set; }
    public string[]? ModArchivePatterns { get; set; }

    // ---- multi-game layout ----
    /// <summary>Named game profiles. The server opens DefaultGame on start; open_game switches.</summary>
    public Dictionary<string, GameProfile>? Games { get; set; }

    /// <summary>Profile opened on start. Defaults to the only/first profile.</summary>
    public string? DefaultGame { get; set; }

    // ---- shared ----
    /// <summary>Default folder exports go to.</summary>
    public string OutputDirectory { get; set; } = "export";

    /// <summary>oodle-data-shared.dll path. If missing, CUE4Parse downloads it.</summary>
    public string? OodleDll { get; set; }

    /// <summary>zlib-ng2.dll path. If missing, CUE4Parse downloads it.</summary>
    public string? ZlibDll { get; set; }

    /// <summary>Log file folder.</summary>
    public string LogDirectory { get; set; } = "logs";

    [JsonIgnore] public string ConfigDirectory { get; private set; } = AppContext.BaseDirectory;

    public const string SingleProfileName = "default";

    public static McpConfig Load(string path)
    {
        var full = Path.GetFullPath(path);
        return Parse(File.ReadAllText(full), Path.GetDirectoryName(full)!);
    }

    public static McpConfig Parse(string json, string configDirectory)
    {
        var cfg = JsonConvert.DeserializeObject<McpConfig>(json) ?? new McpConfig();
        cfg.ConfigDirectory = configDirectory;
        if (cfg.Games is not null)
            cfg.Games = new Dictionary<string, GameProfile>(cfg.Games, StringComparer.OrdinalIgnoreCase);
        return cfg;
    }

    /// <summary>All profiles: the "Games" entries, or one profile named "default" built from the top-level keys.</summary>
    public IReadOnlyDictionary<string, GameProfile> Profiles
    {
        get
        {
            if (Games is { Count: > 0 }) return Games;
            if (string.IsNullOrWhiteSpace(GameDirectory)) return new Dictionary<string, GameProfile>();
            var single = new GameProfile
            {
                GameDirectory = GameDirectory, Game = Game, TexturePlatform = TexturePlatform, AesKey = AesKey,
                DynamicKeys = DynamicKeys, Mappings = Mappings, Language = Language, IncludeMods = IncludeMods
            };
            if (ModArchivePatterns is not null) single.ModArchivePatterns = ModArchivePatterns;
            return new Dictionary<string, GameProfile>(StringComparer.OrdinalIgnoreCase) { [SingleProfileName] = single };
        }
    }

    /// <summary>Name of the profile to open on start, or null when none is configured.</summary>
    public string? DefaultProfileName
    {
        get
        {
            var profiles = Profiles;
            if (!string.IsNullOrWhiteSpace(DefaultGame) && profiles.ContainsKey(DefaultGame)) return profiles.Keys.First(k => k.Equals(DefaultGame, StringComparison.OrdinalIgnoreCase));
            return profiles.Keys.FirstOrDefault();
        }
    }

    public string? Resolve(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        path = Environment.ExpandEnvironmentVariables(path);
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(ConfigDirectory, path));
    }

    /// <summary>
    /// Returns a key value: "env:NAME" reads the environment variable NAME (so the key never has to sit in a file
    /// or in the chat); anything else is returned as is. Throws if the variable is not set.
    /// </summary>
    public static string? ResolveSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (!value.StartsWith("env:", StringComparison.OrdinalIgnoreCase)) return value;
        var name = value[4..].Trim();
        var v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(v))
            throw new InvalidOperationException($"Environment variable '{name}' (referenced as env:{name}) is not set.");
        return v.Trim();
    }

    /// <summary>True if the archive path matches one of the wildcard patterns (case-insensitive, / or \).</summary>
    public static bool MatchesAny(string archivePath, IEnumerable<string>? patterns)
        => patterns is not null && patterns.Any(p =>
            System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(p.Replace('\\', '/'), archivePath.Replace('\\', '/'), true));
}
