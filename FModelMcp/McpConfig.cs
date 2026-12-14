using Newtonsoft.Json;

namespace FModelMcp;

/// <summary>Settings read from config.json. Relative paths are resolved against the config file's folder.</summary>
public sealed class McpConfig
{
    /// <summary>Game install folder (searched recursively for .pak/.utoc), like FModel's game directory.</summary>
    public string GameDirectory { get; set; } = "";

    /// <summary>CUE4Parse EGame name, e.g. GAME_MarvelRivals or GAME_UE5_3.</summary>
    public string Game { get; set; } = "GAME_UE5_3";

    /// <summary>Texture platform (ETexturePlatform name). DesktopMobile for PC games.</summary>
    public string TexturePlatform { get; set; } = "DesktopMobile";

    /// <summary>Main AES key (hex, with or without 0x). Empty if the game is not encrypted.</summary>
    public string? AesKey { get; set; }

    /// <summary>Extra keys: pak GUID (32 hex chars) -> AES key.</summary>
    public Dictionary<string, string>? DynamicKeys { get; set; }

    /// <summary>.usmap mappings file (needed for unversioned UE5 games).</summary>
    public string? Mappings { get; set; }

    /// <summary>Default folder exports go to.</summary>
    public string OutputDirectory { get; set; } = "export";

    /// <summary>oodle-data-shared.dll path. If missing, CUE4Parse downloads it.</summary>
    public string? OodleDll { get; set; }

    /// <summary>zlib-ng2.dll path. If missing, CUE4Parse downloads it.</summary>
    public string? ZlibDll { get; set; }

    /// <summary>Localization language to load (ELanguage name), or null/"" to skip.</summary>
    public string? Language { get; set; } = "English";

    /// <summary>Mount archives matching ModArchivePatterns too (your installed mods). Can be switched with the reload tool.</summary>
    public bool IncludeMods { get; set; } = false;

    /// <summary>Wildcard patterns (full archive path) that count as mods.</summary>
    public string[] ModArchivePatterns { get; set; } = ["*/Paks/mods/*", "*/Paks/~mods/*"];

    /// <summary>Log file folder.</summary>
    public string LogDirectory { get; set; } = "logs";

    [JsonIgnore] public string ConfigDirectory { get; private set; } = AppContext.BaseDirectory;

    public static McpConfig Load(string path)
    {
        var full = Path.GetFullPath(path);
        var cfg = JsonConvert.DeserializeObject<McpConfig>(File.ReadAllText(full)) ?? new McpConfig();
        cfg.ConfigDirectory = Path.GetDirectoryName(full)!;
        return cfg;
    }

    public string? Resolve(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        path = Environment.ExpandEnvironmentVariables(path);
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(ConfigDirectory, path));
    }
}


