using System.Text.Json;
using XQueryMcpServer;
using Xunit;

namespace XQueryMcpServer.Tests;

public class VersionLintTests
{
    private static JsonElement[] Errors(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        return doc.RootElement.GetProperty("errors").EnumerateArray().Select(e => e.Clone()).ToArray();
    }

    [Fact]
    public async Task Validate_RejectsFeatureNewerThanPrologVersion()
    {
        var errors = Errors(await ExecutionTools.Validate(T.Index, T.Access, "xquery version \"3.0\";\nmap { 'a': 1 }"));
        var error = Assert.Single(errors);
        Assert.Equal("XMCP0005", error.GetProperty("code").GetString());
        Assert.Equal("map constructor is not in XQuery 3.0 (added in 3.1)", error.GetProperty("message").GetString());
        Assert.Equal(2, error.GetProperty("line").GetInt32());
    }

    [Fact]
    public async Task Validate_VersionParameter_OverridesProlog()
    {
        var errors = Errors(await ExecutionTools.Validate(T.Index, T.Access, "xquery version \"3.1\"; 'a' || 'b'", version: "1.0"));
        Assert.Contains(errors, e => e.GetProperty("message").GetString() ==
            "string concatenation operator (||) is not in XQuery 1.0 (added in 3.0)");
    }

    [Fact]
    public async Task Validate_RejectsFunctionNewerThanVersion()
    {
        var errors = Errors(await ExecutionTools.Validate(T.Index, T.Access, "fn:sort((3, 1, 2))", version: "3.0"));
        Assert.Contains(errors, e => e.GetProperty("message").GetString() == "fn:sort is not in XQuery 3.0 (added in 3.1)");
    }

    [Fact]
    public async Task Validate_FatArrow_IsXQuery31()
    {
        var errors = Errors(await ExecutionTools.Validate(T.Index, T.Access, "(1, 2) => count()", version: "3.0"));
        Assert.Contains(errors, e => e.GetProperty("message").GetString() == "arrow operator (=>) is not in XQuery 3.0 (added in 3.1)");
    }

    [Fact]
    public async Task Validate_AcceptsXQuery10Query_WithNoFalsePositives()
    {
        const string query = """
            xquery version "1.0";
            declare namespace x = "urn:x";
            declare variable $doc := <r a="{1 + 1}"><i n="1">a</i><i n="2">b</i></r>;
            declare function local:twice($n as xs:integer) as xs:integer { $n * 2 };
            for $i at $p in $doc//i[@n > 0]
            let $t := string($i)
            where some $c in $doc/i satisfies $c/@n = $i/@n
            order by $t descending
            return
              typeswitch ($i)
                case element(i) return element out { attribute p { $p }, concat($t, '||', local:twice($p)), ($i/@n, $i/text()) }
                default return ()
            , if (empty(()) and exists(1 to 3)) then count(distinct-values((1, 1, 2))) else (),
            (: a comment with map { } and => and || :) tokenize("a b", " "), (1, 2) union () , $doc instance of element()
            """;
        var json = await ExecutionTools.Validate(T.Index, T.Access, query);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), json);
    }

    [Fact]
    public async Task Validate_NoVersion_NoCheck()
    {
        var json = await ExecutionTools.Validate(T.Index, T.Access, "map { 'a': 1 } => map:size()");
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), json);
    }

    [Fact]
    public async Task Validate_UnknownVersionParameter_IsError()
    {
        var error = Assert.Single(Errors(await ExecutionTools.Validate(T.Index, T.Access, "1", version: "2.0")));
        Assert.Equal("XMCP0006", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Evaluate_RunsNewerFeature_WithWarning()
    {
        var json = await T.Evaluate(T.Index, T.Access, "xquery version \"3.0\"; map:size(map { 'a': 1 })");
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), json);
        Assert.Equal("1", doc.RootElement.GetProperty("value").GetString());
        var warnings = doc.RootElement.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).ToArray();
        Assert.Contains("map constructor is not in XQuery 3.0 (added in 3.1)", warnings);
        Assert.Contains("map:size is not in XQuery 3.0 (added in 3.1)", warnings);
    }

    [Fact]
    public async Task Run_WarnsAgainstVersionParameter()
    {
        var compile = await CompileTools.Compile(T.Access, "for $x in (1, 2) group by $k := $x mod 2 return count($x)");
        using var cd = JsonDocument.Parse(compile);
        var handle = cd.RootElement.GetProperty("handle").GetString()!;

        var json = await T.Run(handle, null, null, version: "1.0");
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), json);
        Assert.Contains("group by clause is not in XQuery 1.0 (added in 3.0)",
            doc.RootElement.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
    }

    [Fact]
    public async Task Evaluate_NoWarnings_WhenWithinVersion()
    {
        var json = await T.Evaluate(T.Index, T.Access, "xquery version \"3.1\"; map:size(map { 'a': 1 })");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("warnings", out _), json);
    }

    [Theory]
    [InlineData("try { 1 } catch * { 2 }", "try/catch expression", "3.0")]
    [InlineData("switch (1) case 1 return 2 default return 3", "switch expression", "3.0")]
    [InlineData("(1, 2) ! (. * 2)", "simple map operator (!)", "3.0")]
    [InlineData("function($x) { $x }(1)", "inline function expression", "3.0")]
    [InlineData("for tumbling window $w in (1, 2) start at $s when true() return $w", "window clause", "3.0")]
    [InlineData("for $x in (1, 2) count $c return $c", "count clause", "3.0")]
    [InlineData("[1, 2]", "array constructor", "3.1")]
    [InlineData("map { 1: 2 }?1", "lookup operator (?)", "3.1")]
    [InlineData("``[a`{1}`b]``", "string constructor (``[...]``)", "3.1")]
    public void Detect_FindsSyntax(string query, string feature, string since)
    {
        var findings = VersionLint.Detect(query, T.Index);
        Assert.Contains(findings, f => f.Feature == feature && f.Since == since);
    }

    [Theory]
    [InlineData("xquery version \"3.0\"; 1", "3.0")]
    [InlineData("(: c :) xquery version '1.0' encoding \"utf-8\"; 1", "1.0")]
    [InlineData("xquery encoding \"utf-8\"; 1", null)]
    [InlineData("1", null)]
    public void PrologVersion_IsRead(string query, string? expected) =>
        Assert.Equal(expected, VersionLint.PrologVersion(query));

    [Fact]
    public async Task XPath_UsesXPathNumbering()
    {
        var json = await T.EvaluateXPath(T.Index, T.Access, "'a' || 'b'", "<r/>", version: "2.0");
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), json);
        Assert.Contains("string concatenation operator (||) is not in XPath 2.0 (added in XPath 3.0)",
            doc.RootElement.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
    }

    [Fact]
    public async Task XPath_31_AcceptsMaps()
    {
        var json = await T.EvaluateXPath(T.Index, T.Access, "map { 1: 2 }?1", "<r/>", version: "3.1");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("warnings", out _), json);
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.5")]
    public async Task XPath_RefusesVersionItCannotCheck(string version)
    {
        var json = await T.EvaluateXPath(T.Index, T.Access, "1", "<r/>", version: version);
        var error = Assert.Single(Errors(json));
        Assert.Equal("XMCP0006", error.GetProperty("code").GetString());
        if (version == "1.0")
            Assert.Contains("XPath 1.0 cannot be checked", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Validate_UpdateFacilitySyntax_IsNotRejectedByXQueryVersion()
    {
        var json = await ExecutionTools.Validate(T.Index, T.Access,
            "xquery version \"1.0\"; copy $c := <a><b/></a> modify (delete node $c/b, rename node $c as 'z') return $c");
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), json);
    }

    [Theory]
    [InlineData("declare variable $s := <a><b>x</b></a>; $s/b/string()")]
    [InlineData("declare variable $a := <a b='1'/>; $a/@b/string()")]
    [InlineData("declare variable $s := <a><b/></a>; ($s//b)[1]/name()")]
    [InlineData("declare variable $s := <a><b/><c/></a>; $s/(b|c)/data(.)")]
    [InlineData("<a/>/string()")]
    public async Task Validate_FunctionCallInLastPathStep_IsNotSimpleMap(string body)
    {
        var json = await ExecutionTools.Validate(T.Index, T.Access, "xquery version \"1.0\"; " + body);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), json);
    }

    [Fact]
    public async Task XPath20_FunctionCallInLastPathStep_IsNotSimpleMap()
    {
        var json = await T.EvaluateXPath(T.Index, T.Access, "a/b/string()", "<a><b>x</b></a>", version: "2.0");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("warnings", out _), json);
    }

    [Theory]
    [InlineData("(1, 2) ! string(.)")]
    [InlineData("(1, 2)!string(.)")]
    public void RealSimpleMap_IsStillFound(string query) =>
        Assert.Contains(VersionLint.Detect(query, T.Index), f => f.Feature == "simple map operator (!)");

    [Theory]
    [InlineData("1 != 2")]
    [InlineData("'!' || ''")]
    public void NotEqualsAndStrings_AreNotSimpleMap(string query) =>
        Assert.DoesNotContain(VersionLint.Detect(query, T.Index), f => f.Feature == "simple map operator (!)");

    [Fact]
    public async Task UserFunctionInDefaultFunctionNamespace_IsNotFn()
    {
        var json = await ExecutionTools.Validate(T.Index, T.Access,
            "xquery version \"1.0\"; declare default function namespace 'urn:mine'; declare function head($a) { $a }; head(1)");
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), json);
    }

    [Fact]
    public void RedeclaredMapPrefix_IsNotMapNamespace() =>
        Assert.DoesNotContain(
            VersionLint.Detect("declare namespace map = 'urn:mymap'; declare function map:get($x) { $x }; map:get(1)", T.Index),
            f => f.Feature == "map:get");

    [Theory]
    [InlineData("declare namespace f = 'http://www.w3.org/2005/xpath-functions'; f:head((1, 2))", "fn:head")]
    [InlineData("Q{http://www.w3.org/2005/xpath-functions}head((1, 2))", "fn:head")]
    [InlineData("fn:head((1, 2))", "fn:head")]
    [InlineData("head((1, 2))", "fn:head")]
    [InlineData("map:size(map { })", "map:size")]
    public void FunctionInRealNamespace_IsChecked(string query, string feature) =>
        Assert.Contains(VersionLint.Detect(query, T.Index), f => f.Feature == feature);
}
