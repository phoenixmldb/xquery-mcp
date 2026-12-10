using System.Text.Json;
using XQueryMcpServer;
using Xunit;

namespace XQueryMcpServer.Tests;

public class LookupVersionTests
{
    [Fact]
    public void LookupFunction_ReturnsSince()
    {
        var text = LookupTools.LookupFunction(T.Index, "fn:sort");
        Assert.Contains("since: 3.1", text, StringComparison.Ordinal);
    }

    [Fact]
    public void LookupFunction_NewerThanVersion_SaysNotIn()
    {
        var text = LookupTools.LookupFunction(T.Index, "fn:sort", version: "3.0");
        Assert.Contains("fn:sort is not in XQuery 3.0 (added in 3.1)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void LookupExpression_NewerThanVersion_SaysNotIn()
    {
        var text = LookupTools.LookupExpression(T.Index, "map-constructor", version: "3.0");
        Assert.Contains("not in XQuery 3.0 (added in 3.1)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ListFunctions_FiltersNewerEntries()
    {
        var all = LookupTools.ListFunctions(T.Index);
        var v10 = LookupTools.ListFunctions(T.Index, version: "1.0");
        Assert.Contains("map:merge", all, StringComparison.Ordinal);
        Assert.DoesNotContain("map:merge", v10, StringComparison.Ordinal);
        Assert.DoesNotContain("fn:head", v10, StringComparison.Ordinal);
        Assert.Contains("fn:tokenize", v10, StringComparison.Ordinal);
    }

    [Fact]
    public void ListExpressions_FiltersNewerEntries()
    {
        var v30 = LookupTools.ListExpressions(T.Index, version: "3.0");
        Assert.Contains("switch", v30, StringComparison.Ordinal);
        Assert.DoesNotContain("arrow-operator", v30, StringComparison.Ordinal);
    }

    [Fact]
    public void Search_FiltersNewerEntries()
    {
        var all = LookupTools.Search(T.Index, "map", limit: 50);
        var v10 = LookupTools.Search(T.Index, "map", limit: 50, version: "1.0");
        Assert.Contains("map-merge", all, StringComparison.Ordinal);
        Assert.DoesNotContain("map-merge", v10, StringComparison.Ordinal);
    }

    [Fact]
    public void Lookup_UnknownVersion_IsRejected() =>
        Assert.StartsWith("Unknown XQuery version", LookupTools.ListFunctions(T.Index, version: "9.9"), StringComparison.Ordinal);

    [Fact]
    public void Find_ExactBeforeFuzzy()
    {
        // "string" must be fn:string, not the first entry whose name merely contains "string".
        var (entry, fuzzy) = T.Index.Find("string");
        Assert.False(fuzzy);
        Assert.Equal("fn-string", entry!.Name);
    }

    [Fact]
    public void Find_BareSize_IsFuzzy_NotSilentlyMapOrArray()
    {
        // map:size and array:size share a local name; neither may answer "size" as an exact match.
        var (entry, fuzzy) = T.Index.Find("size");
        Assert.True(fuzzy);
        Assert.NotNull(entry);
        Assert.Equal("array-size", T.Index.LookupExact("array:size")!.Name);
        Assert.Equal("map-size", T.Index.LookupExact("map:size")!.Name);
    }

    [Fact]
    public void CompareVersions_MarksFuzzyResult()
    {
        var json = LookupTools.CompareVersions(T.Index, "tokeniz");
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("fuzzy").GetBoolean());
        Assert.Equal("fn-tokenize", doc.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public void CompareVersions_ExactResult_IsNotFuzzy()
    {
        var json = LookupTools.CompareVersions(T.Index, "fn:head");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("fuzzy", out _));
        Assert.Equal("3.0", doc.RootElement.GetProperty("since").GetString());
    }

    [Fact]
    public void LookupExpression_FuzzyResult_IsMarked()
    {
        var text = LookupTools.LookupExpression(T.Index, "typesw");
        Assert.StartsWith("_Fuzzy match:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void UpdateFacilityEntries_AreNotFilteredByXQueryVersion()
    {
        var search = LookupTools.Search(T.Index, "insert", limit: 50, version: "1.0");
        Assert.Contains("since XQuery Update Facility 1.0", search, StringComparison.Ordinal);

        var lookup = LookupTools.LookupExpression(T.Index, "transform-copy", version: "1.0");
        Assert.Contains("since: XQuery Update Facility 1.0", lookup, StringComparison.Ordinal);
        Assert.DoesNotContain("not in XQuery", lookup, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(LookupTools.CompareVersions(T.Index, "rename"));
        Assert.Equal("xquf", doc.RootElement.GetProperty("spec").GetString());
        Assert.Equal("1.0", doc.RootElement.GetProperty("since").GetString());
    }
}
