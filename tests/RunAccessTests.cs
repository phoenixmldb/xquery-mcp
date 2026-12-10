using System.Text.Json;
using XQueryMcpServer;
using Xunit;

namespace XQueryMcpServer.Tests;

public sealed class RunAccessTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;

    public RunAccessTests()
    {
        _root = Directory.CreateTempSubdirectory("xqmcp-root-").FullName;
        _outside = Directory.CreateTempSubdirectory("xqmcp-out-").FullName;
        File.WriteAllText(Path.Combine(_root, "a.xml"), "<r>inside</r>");
        File.WriteAllText(Path.Combine(_root, "t.txt"), "text inside");
        File.WriteAllText(Path.Combine(_outside, "b.xml"), "<r>outside</r>");
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    private static string Uri(string path) => new Uri(path).AbsoluteUri;

    private static (bool Ok, string? Value, string? Code) Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var ok = doc.RootElement.GetProperty("ok").GetBoolean();
        return ok
            ? (true, doc.RootElement.TryGetProperty("value", out var v) ? v.GetString() : null, null)
            : (false, null, doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Doc_IsRefused_ByDefault()
    {
        var file = Path.Combine(_root, "a.xml");
        var json = await ExecutionTools.Evaluate(T.Index, T.Access, $"doc('{Uri(file)}')/r/string()");
        var (ok, _, code) = Read(json);
        Assert.False(ok, json);
        // The engine's own code stays; the message tells how to allow the read.
        Assert.Equal("FODC0002", code);
        Assert.Contains("--allow-root", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ModuleImportByLocation_IsRefused_ByDefault_WithHint()
    {
        var module = Path.Combine(_root, "m.xqm");
        File.WriteAllText(module, "module namespace m = 'urn:m'; declare function m:f() { 1 };");
        var json = ExecutionTools.Validate(T.Index, T.Access, $"import module namespace m = 'urn:m' at '{Uri(module)}'; m:f()");
        Assert.False(Read(json).Ok, json);
        Assert.Contains("--allow-root", json, StringComparison.Ordinal);

        var allowed = ExecutionTools.Validate(T.Index, new RunAccess([_root], false, TimeSpan.FromSeconds(30)),
            $"import module namespace m = 'urn:m' at '{Uri(module)}'; m:f()");
        Assert.True(Read(allowed).Ok, allowed);
    }

    [Fact]
    public async Task RefusalWithoutEngineCode_IsXmcp0007()
    {
        var json = await QueryRunner.ExecuteAsync(
            _ => throw new PhoenixmlDb.XQuery.Security.ResourceAccessDeniedException(
                "file:///x", PhoenixmlDb.XQuery.Security.ResourceAccessKind.ReadDocument, "test"),
            T.Access, [], CancellationToken.None);
        var (ok, _, code) = Read(json);
        Assert.False(ok);
        Assert.Equal("XMCP0007", code);
        Assert.Contains("--allow-root", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnparsedText_IsRefused_ByDefault()
    {
        var file = Path.Combine(_root, "t.txt");
        var (ok, _, _) = Read(await ExecutionTools.Evaluate(T.Index, T.Access, $"unparsed-text('{Uri(file)}')"));
        Assert.False(ok);
    }

    [Fact]
    public async Task Doc_IsRefused_ByDefault_WithVariables()
    {
        // The variables path runs a compiled plan on its own engine; it must carry the policy too.
        var file = Path.Combine(_root, "a.xml");
        var json = await ExecutionTools.Evaluate(T.Index, T.Access,
            $"declare variable $x external; doc('{Uri(file)}')/r/string()", variables: """{"x": 1}""");
        Assert.False(Read(json).Ok, json);
    }

    [Fact]
    public async Task Doc_IsAllowed_UnderAllowRoot()
    {
        var access = new RunAccess([_root], allowNetwork: false, TimeSpan.FromSeconds(30));
        var file = Path.Combine(_root, "a.xml");
        var json = await ExecutionTools.Evaluate(T.Index, access, $"doc('{Uri(file)}')/r/string()");
        var (ok, value, _) = Read(json);
        Assert.True(ok, json);
        Assert.Equal("inside", value);

        var text = await ExecutionTools.Evaluate(T.Index, access, $"unparsed-text('{Uri(Path.Combine(_root, "t.txt"))}')");
        Assert.Equal("text inside", Read(text).Value);
    }

    [Fact]
    public async Task Doc_OutsideAllowRoot_IsRefused()
    {
        var access = new RunAccess([_root], allowNetwork: false, TimeSpan.FromSeconds(30));
        var file = Path.Combine(_outside, "b.xml");
        var json = await ExecutionTools.Evaluate(T.Index, access, $"doc('{Uri(file)}')/r/string()");
        Assert.False(Read(json).Ok, json);
    }

    [Fact]
    public async Task InlineInput_Works_ByDefault()
    {
        var json = await ExecutionTools.Evaluate(T.Index, T.Access, "/r/string()", inputXml: "<r>inline</r>");
        Assert.Equal("inline", Read(json).Value);
    }

    [Fact]
    public async Task Timeout_StopsLongQuery()
    {
        var access = new RunAccess([], allowNetwork: false, TimeSpan.FromSeconds(1));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var json = await ExecutionTools.Evaluate(T.Index, access,
            "count(for $i in 1 to 1000000000 return string($i))");
        sw.Stop();
        var (ok, _, code) = Read(json);
        Assert.False(ok, json);
        Assert.Equal("XMCP0004", code);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task ClientCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecutionTools.Evaluate(T.Index, T.Access,
            "count(for $i in 1 to 1000000000 return string($i))", cancellationToken: cts.Token));
    }
}

public class ExpiredHandleTests
{
    [Fact]
    public async Task HandleFromAnotherInstance_IsUnknownOrExpired()
    {
        // A handle is the hash of the query text: valid in form, but this process never compiled it.
        var handle = CompileTools.HandleFor("'compiled somewhere else' || " + Guid.NewGuid().ToString("N"));
        var result = await CompileTools.Run(T.Index, T.Access, handle);
        Assert.True(result.IsError);
        Assert.Contains("unknown or expired handle; call xquery_compile again", T.Text(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvictedHandle_IsUnknownOrExpired_ThenCompileRestoresIt()
    {
        var query = "40 + 2 (: " + Guid.NewGuid().ToString("N") + " :)";
        using var cd = JsonDocument.Parse(CompileTools.Compile(T.Access, query));
        var handle = cd.RootElement.GetProperty("handle").GetString()!;

        // Fill the cache past its capacity: the oldest handle goes.
        for (var i = 0; i <= CompileTools.CacheCapacity; i++)
            CompileTools.Compile(T.Access, $"{i} (: {Guid.NewGuid():N} :)");

        var expired = await CompileTools.Run(T.Index, T.Access, handle);
        Assert.True(expired.IsError);

        // Compiling again gives the same handle, and it runs.
        using var again = JsonDocument.Parse(CompileTools.Compile(T.Access, query));
        Assert.Equal(handle, again.RootElement.GetProperty("handle").GetString());
        using var rd = JsonDocument.Parse(await T.Run(handle, null, null));
        Assert.Equal("42", rd.RootElement.GetProperty("value").GetString());
    }
}
