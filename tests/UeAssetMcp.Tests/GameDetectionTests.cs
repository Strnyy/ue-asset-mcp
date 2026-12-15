using System.Text;
using UeAssetMcp;

namespace UeAssetMcp.Tests;

public sealed class GameDetectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ue-asset-mcp-tests-" + Guid.NewGuid().ToString("N"));

    public GameDetectionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    [Theory]
    [InlineData("++UE5+Release-5.3", 5, 3)]
    [InlineData("++UE4+Release-4.27-CL-12345", 4, 27)]
    [InlineData("++UE5+Release-5.4+Foo", 5, 4)]
    public void ParseEngineVersion_ReadsMajorMinor(string branch, int major, int minor)
        => Assert.Equal((major, minor), GameDetection.ParseEngineVersion(branch));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("++UE5+Main")]
    public void ParseEngineVersion_UnknownGivesNull(string? branch)
        => Assert.Null(GameDetection.ParseEngineVersion(branch));

    [Theory]
    [InlineData("5.3", "GAME_UE5_3")]
    [InlineData("UE5.3", "GAME_UE5_3")]
    [InlineData("4.27", "GAME_UE4_27")]
    [InlineData("GAME_UE5_1", "GAME_UE5_1")]
    [InlineData("ue5_2", "GAME_UE5_2")]
    [InlineData("GAME_MarvelRivals", "GAME_MarvelRivals")]
    [InlineData("MarvelRivals", "GAME_MarvelRivals")]
    public void NormalizeGame_AcceptsCommonSpellings(string input, string expected)
        => Assert.Equal(expected, GameDetection.NormalizeGame(input));

    [Fact]
    public void NormalizeGame_RejectsGarbage()
        => Assert.Throws<ArgumentException>(() => GameDetection.NormalizeGame("definitely not a version"));

    [Fact]
    public void SuggestGames_PutsGameSpecificBeforeGeneric()
    {
        var s = GameDetection.SuggestGames((5, 3), ["Marvel Rivals"]);
        Assert.Equal("GAME_MarvelRivals", s[0]);
        Assert.Equal("GAME_UE5_3", s[^1]);
    }

    [Fact]
    public void SuggestGames_IgnoresLooseNameMatches()
        => Assert.DoesNotContain("GAME_MARVELTokonFightingSouls", GameDetection.SuggestGames(null, ["Marvel", "MarvelRivals"]));

    [Fact]
    public void SuggestGames_WithoutHintsGivesGenericOnly()
        => Assert.Equal(["GAME_UE4_27"], GameDetection.SuggestGames((4, 27), ["xy"]));

    [Fact]
    public void ProjectOf_FindsFolderAboveContentPaks()
    {
        Assert.Equal("MyGame", GameDetection.ProjectOf(@"C:\Games\My Game\MyGame\Content\Paks"));
        Assert.Equal("MyGame", GameDetection.ProjectOf("/x/MyGame/Content/Paks/mods"));
        Assert.Null(GameDetection.ProjectOf(@"D:\x\Data"));
    }

    [Fact]
    public void GuessProjectName_PrefersProjectWithMostData()
    {
        GameDetection.ArchiveInfo A(string path, long size) => new(path, "pak", size);
        var name = GameDetection.GuessProjectName([
            A(@"D:\G\Engine\Programs\CrashReportClient\Content\Paks\CrashReportClient.pak", 50),
            A(@"D:\G\Big\Content\Paks\pakchunk0-Windows.pak", 5000),
            A(@"D:\G\Big\Content\Paks\mods\x.pak", 10)]);
        Assert.Equal("Big", name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FindEngineBranch_FindsAsciiAndUtf16Strings(bool wide)
    {
        var exe = Path.Combine(_root, $"t{wide}.exe");
        var junk = new byte[5000];
        new Random(1).NextBytes(junk);
        var text = "++UE5+Release-5.3\0";
        var bytes = wide ? Encoding.Unicode.GetBytes(text) : Encoding.ASCII.GetBytes(text);
        File.WriteAllBytes(exe, [.. junk, .. bytes, .. junk]);

        Assert.Equal("++UE5+Release-5.3", GameDetection.FindEngineBranch(exe));
    }

    [Fact]
    public void FindEngineBranch_FindsStringAcrossChunkBoundary()
    {
        var exe = Path.Combine(_root, "boundary.exe");
        // the string starts 8 bytes before the end of the first 1024-byte chunk
        var s = Encoding.ASCII.GetBytes("++UE4+Release-4.27\0");
        File.WriteAllBytes(exe, [.. new byte[1024 - 8], .. s, .. new byte[2000]]);

        Assert.Equal("++UE4+Release-4.27", GameDetection.FindEngineBranch(exe, chunkSize: 1024));
    }

    [Fact]
    public void FindEngineBranch_NoStringGivesNull()
    {
        var exe = Path.Combine(_root, "none.exe");
        File.WriteAllBytes(exe, new byte[4096]);
        Assert.Null(GameDetection.FindEngineBranch(exe));
    }

    [Fact]
    public void Detect_FindsArchivesProjectAndShippingExe()
    {
        var paks = Directory.CreateDirectory(Path.Combine(_root, "Game", "Cool", "Content", "Paks"));
        File.WriteAllBytes(Path.Combine(paks.FullName, "pakchunk0-Windows.pak"), new byte[10]);
        File.WriteAllBytes(Path.Combine(paks.FullName, "global.utoc"), new byte[10]);
        var bin = Directory.CreateDirectory(Path.Combine(_root, "Game", "Cool", "Binaries", "Win64"));
        File.WriteAllBytes(Path.Combine(bin.FullName, "Tool.exe"), new byte[10]);
        File.WriteAllBytes(Path.Combine(bin.FullName, "Cool-Win64-Shipping.exe"), Encoding.ASCII.GetBytes("xx++UE5+Release-5.1\0yy"));
        File.WriteAllBytes(Path.Combine(bin.FullName, "chromium-resources.pak"), new byte[10]); // not an Unreal archive

        var r = GameDetection.Detect(Path.Combine(_root, "Game"));

        Assert.Equal(2, r.Archives.Count);
        Assert.Equal("Cool", r.ProjectName);
        Assert.EndsWith("Cool-Win64-Shipping.exe", r.Executables[0]);
        Assert.Equal((5, 1), r.EngineVersion);
        Assert.Contains("GAME_UE5_1", r.SuggestedGames);
    }
}
