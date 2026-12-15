using UeAssetMcp;

namespace UeAssetMcp.Tests;

public class JsonDiffTests
{
    [Fact]
    public void IdenticalDocuments_HaveNoChanges()
    {
        var changes = JsonDiff.Diff("""{"a":1,"b":[1,2]}""", """{"b":[1,2],"a":1}""", 100, out var total);
        Assert.Empty(changes);
        Assert.Equal(0, total);
    }

    [Fact]
    public void ReportsAddedRemovedAndChanged()
    {
        var changes = JsonDiff.Diff("""{"keep":1,"gone":true,"val":"x"}""", """{"keep":1,"val":"y","new":2}""", 100, out _);

        Assert.Contains(changes, c => c is { Path: "$.gone", Kind: JsonDiff.Kind.Removed });
        Assert.Contains(changes, c => c is { Path: "$.new", Kind: JsonDiff.Kind.Added, Right: "2" });
        Assert.Contains(changes, c => c is { Path: "$.val", Kind: JsonDiff.Kind.Changed, Left: "\"x\"", Right: "\"y\"" });
        Assert.Equal(3, changes.Count);
    }

    [Fact]
    public void ExportArrays_AreMatchedByName_NotIndex()
    {
        var left = """[{"Name":"A","Type":"T","Properties":{"Speed":1}},{"Name":"B","Properties":{}}]""";
        var right = """[{"Name":"B","Properties":{}},{"Name":"A","Type":"T","Properties":{"Speed":2}}]""";

        var change = Assert.Single(JsonDiff.Diff(left, right, 100, out _));
        Assert.Equal("$[A].Properties.Speed", change.Path);
    }

    [Fact]
    public void PlainArrays_AreMatchedByIndex()
    {
        var changes = JsonDiff.Diff("[1,2,3]", "[1,5]", 100, out _);
        Assert.Contains(changes, c => c is { Path: "$[1]", Kind: JsonDiff.Kind.Changed });
        Assert.Contains(changes, c => c is { Path: "$[2]", Kind: JsonDiff.Kind.Removed });
    }

    [Fact]
    public void MaxChanges_LimitsListButCountsAll()
    {
        var changes = JsonDiff.Diff("""{"a":1,"b":1,"c":1}""", """{"a":2,"b":2,"c":2}""", 2, out var total);
        Assert.Equal(2, changes.Count);
        Assert.Equal(3, total);
    }

    [Fact]
    public void LongValues_AreShortened()
    {
        var big = new string('x', 500);
        var change = Assert.Single(JsonDiff.Diff($$"""{"s":"{{big}}"}""", """{"s":"y"}""", 10, out _));
        Assert.Contains("(502 chars)", change.Left);
    }
}
