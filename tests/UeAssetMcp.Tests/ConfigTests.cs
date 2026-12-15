using UeAssetMcp;

namespace UeAssetMcp.Tests;

public class ConfigTests
{
    private const string Dir = @"C:\cfg";

    [Fact]
    public void FlatConfig_BecomesSingleDefaultProfile()
    {
        var cfg = McpConfig.Parse("""
            { "GameDirectory": "D:\\Games\\X", "Game": "GAME_UE5_3", "Mappings": "m.usmap", "IncludeMods": true }
            """, Dir);

        var p = Assert.Single(cfg.Profiles);
        Assert.Equal(McpConfig.SingleProfileName, p.Key);
        Assert.Equal(@"D:\Games\X", p.Value.GameDirectory);
        Assert.Equal("m.usmap", p.Value.Mappings);
        Assert.True(p.Value.IncludeMods);
        Assert.Contains("*/Paks/mods/*", p.Value.ModArchivePatterns);
        Assert.Equal(McpConfig.SingleProfileName, cfg.DefaultProfileName);
    }

    [Fact]
    public void GamesSection_IsCaseInsensitive_AndHonoursDefaultGame()
    {
        var cfg = McpConfig.Parse("""
            {
              "DefaultGame": "second",
              "Games": {
                "First":  { "GameDirectory": "A", "Game": "GAME_UE4_27" },
                "Second": { "GameDirectory": "B", "Game": "GAME_UE5_3", "ModArchivePatterns": ["*/x/*"] }
              }
            }
            """, Dir);

        Assert.Equal(2, cfg.Profiles.Count);
        Assert.Equal("Second", cfg.DefaultProfileName);
        Assert.True(cfg.Profiles.ContainsKey("FIRST"));
        Assert.Equal(["*/x/*"], cfg.Profiles["second"].ModArchivePatterns);
    }

    [Fact]
    public void UnknownDefaultGame_FallsBackToFirstProfile()
    {
        var cfg = McpConfig.Parse("""{ "DefaultGame": "nope", "Games": { "Only": { "GameDirectory": "A" } } }""", Dir);
        Assert.Equal("Only", cfg.DefaultProfileName);
    }

    [Fact]
    public void EmptyConfig_HasNoProfiles()
    {
        var cfg = McpConfig.Parse("{}", Dir);
        Assert.Empty(cfg.Profiles);
        Assert.Null(cfg.DefaultProfileName);
    }

    [Fact]
    public void Resolve_MakesRelativePathsRelativeToConfigFolder()
    {
        var cfg = McpConfig.Parse("{}", Dir);
        Assert.Equal(@"C:\cfg\mappings\a.usmap", cfg.Resolve(@"mappings\a.usmap"));
        Assert.Equal(@"D:\abs", cfg.Resolve(@"D:\abs"));
        Assert.Null(cfg.Resolve("  "));
    }

    [Fact]
    public void ResolveSecret_ReadsEnvironmentVariable()
    {
        var name = "UE_ASSET_MCP_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, " 0xABC ");
        try
        {
            Assert.Equal("0xABC", McpConfig.ResolveSecret("env:" + name));
            Assert.Equal("0xDEF", McpConfig.ResolveSecret("0xDEF"));
            Assert.Null(McpConfig.ResolveSecret(""));
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    [Fact]
    public void ResolveSecret_MissingVariable_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => McpConfig.ResolveSecret("env:UE_ASSET_MCP_SURELY_NOT_SET_42"));
        Assert.Contains("UE_ASSET_MCP_SURELY_NOT_SET_42", ex.Message);
    }

    [Theory]
    [InlineData(@"D:\Game\Content\Paks\mods\cool_P.pak", true)]
    [InlineData(@"D:\Game\Content\Paks\~mods\cool_P.utoc", true)]
    [InlineData(@"D:\Game\Content\Paks\LogicMods\x.pak", true)]
    [InlineData(@"D:\Game\Content\Paks\pakchunk0-Windows.pak", false)]
    public void ModPatterns_MatchWithEitherSlash(string path, bool expected)
        => Assert.Equal(expected, McpConfig.MatchesAny(path, new GameProfile().ModArchivePatterns));

    [Fact]
    public void Clone_DoesNotShareScalarChanges()
    {
        var p = new GameProfile { Game = "GAME_UE5_3" };
        var c = p.Clone();
        c.Game = "GAME_UE4_27";
        Assert.Equal("GAME_UE5_3", p.Game);
    }
}
