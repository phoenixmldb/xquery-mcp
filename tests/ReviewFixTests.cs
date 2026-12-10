using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using XQueryMcpServer;
using Xunit;

namespace XQueryMcpServer.Tests;

/// <summary>A loopback HTTP server that accepts connections and never answers.</summary>
internal sealed class SilentServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _clients = [];
    private readonly CancellationTokenSource _cts = new();

    public SilentServer()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public string Url(string path) => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{path}";

    private async Task AcceptAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                lock (_clients)
                    _clients.Add(client);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        lock (_clients)
        {
            foreach (var c in _clients)
                c.Dispose();
        }
        _cts.Dispose();
    }
}

/// <summary>The compile step runs under the server timeout.</summary>
public sealed class CompileTimeoutTests : IDisposable
{
    private readonly SilentServer _server = new();
    private readonly RunAccess _access = new([], allowNetwork: true, TimeSpan.FromSeconds(2));

    public void Dispose() => _server.Dispose();

    private string Query => $"import module namespace m = 'urn:m' at '{_server.Url("m.xqm")}'; 1";

    private static string Code(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString()!;
    }

    private static async Task<(string Json, TimeSpan Took)> Timed(Func<Task<string>> call)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var json = await call();
        return (json, sw.Elapsed);
    }

    [Fact]
    public async Task Validate_StopsAtTimeout()
    {
        var (json, took) = await Timed(() => ExecutionTools.Validate(T.Index, _access, Query));
        Assert.Equal("XMCP0004", Code(json));
        Assert.True(took < TimeSpan.FromSeconds(10), $"took {took}");
    }

    [Fact]
    public async Task Compile_StopsAtTimeout()
    {
        var (json, took) = await Timed(() => CompileTools.Compile(_access, Query + " (: " + Guid.NewGuid().ToString("N") + " :)"));
        Assert.Equal("XMCP0004", Code(json));
        Assert.True(took < TimeSpan.FromSeconds(10), $"took {took}");
    }

    [Fact]
    public async Task Evaluate_StopsAtTimeout()
    {
        var (json, took) = await Timed(() => T.Evaluate(T.Index, _access, Query));
        Assert.Equal("XMCP0004", Code(json));
        Assert.True(took < TimeSpan.FromSeconds(10), $"took {took}");
    }

    [Fact]
    public async Task Compile_StopsOnClientCancellation()
    {
        var access = new RunAccess([], allowNetwork: true, TimeSpan.FromSeconds(60));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecutionTools.Validate(T.Index, access, Query, cancellationToken: cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }
}

/// <summary>Bad input is a tool error with a clear code, not an exception.</summary>
public class BadInputTests
{
    private static (bool IsError, string Code, string Json) Read(CallToolResult result)
    {
        var json = T.Text(result);
        using var doc = JsonDocument.Parse(json);
        return (result.IsError == true, doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString()!, json);
    }

    [Theory]
    [InlineData("<a>")]
    [InlineData("<a>&undeclared;</a>")]
    public async Task BadInputXml_IsToolError(string xml)
    {
        var (isError, code, json) = Read(await ExecutionTools.Evaluate(T.Index, T.Access, "count(//*)", inputXml: xml));
        Assert.True(isError, json);
        Assert.Equal("XML", code);

        (isError, code, json) = Read(await ExecutionTools.EvaluateXPath(T.Index, T.Access, "count(//*)", xml));
        Assert.True(isError, json);
        Assert.Equal("XML", code);

        using var cd = JsonDocument.Parse(await CompileTools.Compile(T.Access, "count(//*)"));
        (isError, code, json) = Read(await CompileTools.Run(T.Index, T.Access, cd.RootElement.GetProperty("handle").GetString()!, inputXml: xml));
        Assert.True(isError, json);
        Assert.Equal("XML", code);
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("42")]
    [InlineData("not json")]
    public async Task BadVariables_IsToolError(string variables)
    {
        var (isError, code, json) = Read(await ExecutionTools.Evaluate(T.Index, T.Access, "1", variables: variables));
        Assert.True(isError, json);
        Assert.Equal("XMCP0002", code);

        using var cd = JsonDocument.Parse(await CompileTools.Compile(T.Access, "1"));
        (isError, code, json) = Read(await CompileTools.Run(T.Index, T.Access, cd.RootElement.GetProperty("handle").GetString()!, variables: variables));
        Assert.True(isError, json);
        Assert.Equal("XMCP0002", code);
    }

    [Fact]
    public async Task Evaluate_CompilesOnce()
    {
        // A query error comes back from the single compile with its location.
        var json = await T.Evaluate(T.Index, T.Access, "1 +");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("errors")[0].TryGetProperty("line", out _), json);
    }
}
