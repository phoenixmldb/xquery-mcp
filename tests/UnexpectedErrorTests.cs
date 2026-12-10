using System.IO.Pipelines;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using XQueryMcpServer;
using Xunit;

namespace XQueryMcpServer.Tests;

public class UnexpectedErrorTests
{
    private static (string Code, string Message) First(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean(), json);
        var e = doc.RootElement.GetProperty("errors")[0];
        return (e.GetProperty("code").GetString()!, e.GetProperty("message").GetString()!);
    }

    [Fact]
    public async Task RunnerTurnsUnexpectedExceptionIntoXmcp0009()
    {
        var outcome = await QueryRunner.ExecuteAsync(
            _ => throw new InvalidOperationException("injected"), T.Access, [], CancellationToken.None);
        Assert.True(outcome.IsError);
        var (code, message) = First(outcome.Json);
        Assert.Equal("XMCP0009", code);
        Assert.Contains("injected", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClientCancellation_StillLeaves()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => QueryRunner.ExecuteAsync(
            ct => { ct.ThrowIfCancellationRequested(); return Task.FromResult(""); }, T.Access, [], cts.Token));
    }

    [Theory]
    [InlineData("fn:error()", "FOER0000", "Error raised by fn:error")]
    [InlineData("fn:error(xs:QName('err:FOER0000'), 'desc one')", "FOER0000", "desc one")]
    [InlineData("fn:error(QName('http://www.w3.org/2005/xqt-errors', 'err:XPTY0004'), 'desc two')", "XPTY0004", "desc two")]
    [InlineData("fn:error(QName('urn:x', 'my:e'), 'desc three')", "Q{urn:x}e", "desc three")]
    public async Task FnError_GivesItsQNameAndDescription(string query, string code, string message)
    {
        var (actualCode, actualMessage) = First(await T.Evaluate(T.Index, T.Access, query));
        Assert.Equal(code, actualCode);
        Assert.Equal(message, actualMessage);
    }

    [Theory]
    [InlineData("FOER0000", null, "FOER0000")]
    [InlineData("err:XPTY0004", "http://www.w3.org/2005/xqt-errors", "XPTY0004")]
    [InlineData("e", "urn:x", "Q{urn:x}e")]
    [InlineData("my:e", "urn:x", "Q{urn:x}e")]
    [InlineData("plain", "", "Q{}plain")]
    public void ErrorCodeOf_FormatsQName(string code, string? ns, string expected) =>
        Assert.Equal(expected, QueryRunner.ErrorCodeOf(code, ns));
}

[Collection(SerialCollection.Name)]
public class UnexpectedErrorInToolTests
{
    public static PhoenixmlDb.XQuery.SerializationOptions Throws(string query, Uri? baseUri, PhoenixmlDb.XQuery.Security.ResourcePolicy policy, PhoenixmlDb.XQuery.OutputMethod method) =>
        throw new NotSupportedException("injected in the serialization reader");

    [Fact]
    public async Task UnexpectedExceptionInRun_IsXmcp0009ToolError()
    {
        var saved = QueryRunner.PolicyAwareSerializationReader;
        QueryRunner.PolicyAwareSerializationReader = typeof(UnexpectedErrorInToolTests).GetMethod(nameof(Throws), BindingFlags.Public | BindingFlags.Static);
        try
        {
            var result = await ExecutionTools.Evaluate(T.Index, T.Access, "1 + 1");
            Assert.True(result.IsError);
            Assert.Contains("\"code\":\"XMCP0009\"", T.Text(result), StringComparison.Ordinal);
        }
        finally
        {
            QueryRunner.PolicyAwareSerializationReader = saved;
        }
    }
}

/// <summary>The call-tool filter catches what a tool throws, for every tool.</summary>
public sealed class UnexpectedErrorFilterTests : IAsyncDisposable
{
    private readonly Pipe _in = new();
    private readonly Pipe _out = new();
    private readonly CancellationTokenSource _cts = new();
    private ServiceProvider? _services;
    private Task _server = Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        await _in.Writer.CompleteAsync();
        await _out.Writer.CompleteAsync();
        try { await _server; } catch (OperationCanceledException) { }
        if (_services != null) await _services.DisposeAsync();
        _cts.Dispose();
    }

    [Fact]
    public async Task ThrowingTool_GivesXmcp0009()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddXQueryMcp(T.Index, T.Access)
            .WithTools([McpServerTool.Create(string () => throw new InvalidOperationException("boom"), new() { Name = "boom" })])
            .WithStreamServerTransport(_in.Reader.AsStream(), _out.Writer.AsStream());
        _services = services.BuildServiceProvider();
        _server = _services.GetRequiredService<McpServer>().RunAsync(_cts.Token);

        await using var client = await McpClient.CreateAsync(
            new StreamClientTransport(_in.Writer.AsStream(), _out.Reader.AsStream()),
            new McpClientOptions { DiscoverProbeTimeout = TimeSpan.FromSeconds(30) });
        var result = await client.CallToolAsync("boom");
        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains("\"code\":\"XMCP0009\"", text, StringComparison.Ordinal);
        Assert.Contains("boom", text, StringComparison.Ordinal);
    }
}
