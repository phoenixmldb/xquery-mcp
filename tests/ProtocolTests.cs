using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using XQueryMcpServer;
using Xunit;

namespace XQueryMcpServer.Tests;

/// <summary>Protocol versions as the 2.4 SDK names them (its constants are internal).</summary>
internal static class Versions
{
    public const string July2026 = "2026-07-28";
    public const string November2025 = "2025-11-25";
}

/// <summary>Shared protocol assertions, run over each transport.</summary>
internal static class ProtocolChecks
{
    public static async Task ListToolsIsCacheableSortedAndAnnotated(McpClient client, bool openWorld = false)
    {
        var result = await client.ListToolsAsync(new ListToolsRequestParams());

        Assert.Equal(McpSetup.CacheTimeToLive, result.TimeToLive);
        Assert.Equal(CacheScope.Public, result.CacheScope);

        var names = result.Tools.Select(t => t.Name).ToList();
        Assert.Equal(names.Order(StringComparer.Ordinal), names);
        Assert.Contains("xquery_evaluate", names);

        foreach (var tool in result.Tools)
        {
            var a = tool.Annotations;
            Assert.NotNull(a);
            Assert.False(string.IsNullOrEmpty(a.Title ?? tool.Title), $"{tool.Name}: no title");
            Assert.NotNull(a.ReadOnlyHint);
            Assert.False(a.DestructiveHint ?? true, $"{tool.Name}: destructive");
            Assert.NotNull(a.IdempotentHint);
            Assert.Equal(openWorld && McpSetup.RunTools.Contains(tool.Name), a.OpenWorldHint);
        }

        // A second list is identical: the order is deterministic.
        var again = await client.ListToolsAsync(new ListToolsRequestParams());
        Assert.Equal(names, again.Tools.Select(t => t.Name));
    }

    public static async Task OtherListsAreCacheable(McpClient client)
    {
        var prompts = await client.ListPromptsAsync(new ListPromptsRequestParams());
        Assert.Equal(CacheScope.Public, prompts.CacheScope);
        Assert.Equal(McpSetup.CacheTimeToLive, prompts.TimeToLive);

        var resources = await client.ListResourcesAsync(new ListResourcesRequestParams());
        Assert.Equal(CacheScope.Public, resources.CacheScope);

        var templates = await client.ListResourceTemplatesAsync(new ListResourceTemplatesRequestParams());
        Assert.Equal(CacheScope.Public, templates.CacheScope);

        var read = await client.ReadResourceAsync("xquery://index");
        Assert.Equal(CacheScope.Public, read.CacheScope);
        Assert.Equal(McpSetup.CacheTimeToLive, read.TimeToLive);
    }

    public static async Task<JsonNode> DiscoverAsync(McpClient client)
    {
        var response = await client.SendRequestAsync(new JsonRpcRequest { Method = RequestMethods.ServerDiscover });
        return response.Result!;
    }

    public static async Task CallEvaluate(McpClient client)
    {
        var result = await client.CallToolAsync("xquery_evaluate", new Dictionary<string, object?> { ["query"] = "1 + 2" });
        Assert.NotEqual(true, result.IsError);
        Assert.Contains("\"value\":\"3\"", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text, StringComparison.Ordinal);
    }
}

/// <summary>The server over a pair of in-process streams, as stdio carries it.</summary>
public sealed class StreamProtocolTests : IAsyncDisposable
{
    private readonly Pipe _clientToServer = new();
    private readonly Pipe _serverToClient = new();
    private readonly CancellationTokenSource _cts = new();
    private ServiceProvider? _services;
    private Task _serverTask = Task.CompletedTask;

    private async Task<McpClient> ConnectAsync(string? protocolVersion, RunAccess? access = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddXQueryMcp(T.Index, access ?? T.Access)
            .WithStreamServerTransport(_clientToServer.Reader.AsStream(), _serverToClient.Writer.AsStream());
        _services = services.BuildServiceProvider();
        _serverTask = _services.GetRequiredService<McpServer>().RunAsync(_cts.Token);

        return await McpClient.CreateAsync(
            new StreamClientTransport(_clientToServer.Writer.AsStream(), _serverToClient.Reader.AsStream()),
            new McpClientOptions { ProtocolVersion = protocolVersion, DiscoverProbeTimeout = TimeSpan.FromSeconds(30) });
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        await _clientToServer.Writer.CompleteAsync();
        await _serverToClient.Writer.CompleteAsync();
        try
        {
            await _serverTask;
        }
        catch (OperationCanceledException)
        {
        }
        if (_services != null)
            await _services.DisposeAsync();
        _cts.Dispose();
    }

    [Fact]
    public async Task LegacyInitializeClient_Works()
    {
        await using var client = await ConnectAsync(Versions.November2025);
        Assert.Equal(Versions.November2025, client.NegotiatedProtocolVersion);
        await ProtocolChecks.CallEvaluate(client);
        var tools = await client.ListToolsAsync(new ListToolsRequestParams());
        Assert.Equal(tools.Tools.Select(t => t.Name).Order(StringComparer.Ordinal), tools.Tools.Select(t => t.Name));
    }

    [Fact]
    public async Task ModernClient_DiscoversAndListsWithCacheHints()
    {
        await using var client = await ConnectAsync(protocolVersion: null);
        Assert.Equal(Versions.July2026, client.NegotiatedProtocolVersion);

        var discover = await ProtocolChecks.DiscoverAsync(client);
        Assert.Contains(Versions.July2026, discover["supportedVersions"]!.AsArray().Select(v => v!.GetValue<string>()));

        await ProtocolChecks.ListToolsIsCacheableSortedAndAnnotated(client);
        await ProtocolChecks.OtherListsAreCacheable(client);
        await ProtocolChecks.CallEvaluate(client);
    }

    [Fact]
    public async Task AllowOptions_ReportRunToolsAsOpenWorld()
    {
        var access = new RunAccess([], allowNetwork: true, TimeSpan.FromSeconds(30));
        await using var client = await ConnectAsync(protocolVersion: null, access);
        await ProtocolChecks.ListToolsIsCacheableSortedAndAnnotated(client, openWorld: true);
    }
}

/// <summary>The server over Streamable HTTP on a loopback port.</summary>
public sealed class HttpProtocolTests : IAsyncLifetime
{
    private WebApplication? _app;
    private Uri _endpoint = null!;

    public async Task InitializeAsync()
    {
        var options = ServerOptions.Parse(["--http", "--urls", "http://127.0.0.1:0"]);
        _app = McpSetup.BuildHttpApp(options, T.Index, T.Access);
        await _app.StartAsync();
        _endpoint = new Uri(_app.Urls.First() + "/");
    }

    public async Task DisposeAsync()
    {
        if (_app != null)
            await _app.DisposeAsync();
    }

    private Task<McpClient> ConnectAsync(string? protocolVersion) =>
        McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = _endpoint, TransportMode = HttpTransportMode.StreamableHttp }),
            new McpClientOptions { ProtocolVersion = protocolVersion, DiscoverProbeTimeout = TimeSpan.FromSeconds(30) });

    [Fact]
    public async Task LegacyInitializeClient_GetsSession()
    {
        await using var client = await ConnectAsync(Versions.November2025);
        Assert.Equal(Versions.November2025, client.NegotiatedProtocolVersion);
        Assert.False(string.IsNullOrEmpty(client.SessionId));
        await ProtocolChecks.CallEvaluate(client);
    }

    [Fact]
    public async Task ModernClient_IsStateless_OnTheSameUrl()
    {
        await using var legacy = await ConnectAsync(Versions.November2025);
        await using var client = await ConnectAsync(protocolVersion: null);
        Assert.Equal(Versions.July2026, client.NegotiatedProtocolVersion);
        Assert.Null(client.SessionId);

        await ProtocolChecks.ListToolsIsCacheableSortedAndAnnotated(client);
        await ProtocolChecks.OtherListsAreCacheable(client);
        await ProtocolChecks.CallEvaluate(client);
        await ProtocolChecks.CallEvaluate(legacy);
    }

    [Fact]
    public async Task CompileHandle_DoesNotDependOnSession()
    {
        // Compile on one stateless request, run on another (each gets a fresh server context),
        // and run from a legacy session too.
        await using var modern = await ConnectAsync(protocolVersion: null);
        await using var legacy = await ConnectAsync(Versions.November2025);
        var compiled = await modern.CallToolAsync("xquery_compile", new Dictionary<string, object?> { ["query"] = "6 * 7" });
        var handle = JsonNode.Parse(((TextContentBlock)compiled.Content[0]).Text)!["handle"]!.GetValue<string>();

        foreach (var client in new[] { modern, legacy })
        {
            var run = await client.CallToolAsync("xquery_run", new Dictionary<string, object?> { ["handle"] = handle });
            Assert.NotEqual(true, run.IsError);
            Assert.Contains("\"value\":\"42\"", ((TextContentBlock)run.Content[0]).Text, StringComparison.Ordinal);
        }

        var unknown = await modern.CallToolAsync("xquery_run", new Dictionary<string, object?> { ["handle"] = "0000000000000000" });
        Assert.True(unknown.IsError);
        Assert.Contains("unknown or expired handle; call xquery_compile again", ((TextContentBlock)unknown.Content[0]).Text, StringComparison.Ordinal);
    }

    private HttpRequestMessage RawDiscover()
    {
        const string body = """
            {"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{
              "io.modelcontextprotocol/protocolVersion":"2026-07-28",
              "io.modelcontextprotocol/clientInfo":{"name":"raw","version":"1.0"},
              "io.modelcontextprotocol/clientCapabilities":{}}}}
            """;
        var request = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", Versions.July2026);
        request.Headers.Add("Mcp-Method", "server/discover");
        return request;
    }

    private static async Task<JsonNode> ReadJson(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            text = text.Split('\n').First(l => l.StartsWith("data:", StringComparison.Ordinal))["data:".Length..].Trim();
        return JsonNode.Parse(text)!;
    }

    [Fact]
    public async Task RawDiscover_ListsVersions_AndSetsNoSessionId()
    {
        using var http = new HttpClient();
        using var request = RawDiscover();
        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Mcp-Session-Id"));
        var json = await ReadJson(response);
        var versions = json["result"]!["supportedVersions"]!.AsArray().Select(v => v!.GetValue<string>()).ToList();
        Assert.Contains(Versions.July2026, versions);
    }

    [Fact]
    public async Task ForeignOrigin_IsRefused()
    {
        using var http = new HttpClient();
        using var request = RawDiscover();
        request.Headers.Add("Origin", "http://attacker.example");
        using var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task LoopbackOrigin_IsAccepted()
    {
        using var http = new HttpClient();
        using var request = RawDiscover();
        request.Headers.Add("Origin", $"http://localhost:{_endpoint.Port}");
        using var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("http://localhost:5173")]      // a page on another local port
    [InlineData("http://127.0.0.1:1")]
    [InlineData("https://127.0.0.1:{port}")]   // another scheme
    [InlineData("null")]
    public async Task OtherLocalOrigin_IsRefused(string origin)
    {
        using var http = new HttpClient();
        using var request = RawDiscover();
        request.Headers.Add("Origin", origin.Replace("{port}", _endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        using var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ForeignHostHeader_IsRefused()
    {
        using var http = new HttpClient();
        using var request = RawDiscover();
        request.Headers.Host = "attacker.example";
        using var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}

/// <summary>--allowed-host adds a name the server answers to, for Host and Origin.</summary>
public sealed class AllowedHostTests : IAsyncLifetime
{
    private WebApplication? _app;
    private Uri _endpoint = null!;

    public async Task InitializeAsync()
    {
        var options = ServerOptions.Parse(["--http", "--urls", "http://127.0.0.1:0", "--allowed-host", "mcp.example"]);
        _app = McpSetup.BuildHttpApp(options, T.Index, T.Access);
        await _app.StartAsync();
        _endpoint = new Uri(_app.Urls.First() + "/");
    }

    public async Task DisposeAsync()
    {
        if (_app != null)
            await _app.DisposeAsync();
    }

    private async Task<HttpStatusCode> Send(string host, string? origin)
    {
        const string body = """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"raw","version":"1.0"},"io.modelcontextprotocol/clientCapabilities":{}}}}""";
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", Versions.July2026);
        request.Headers.Add("Mcp-Method", "server/discover");
        request.Headers.Host = $"{host}:{_endpoint.Port}";
        if (origin != null)
            request.Headers.Add("Origin", origin);
        using var response = await http.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task AllowedHost_IsAcceptedAsHostAndOrigin()
    {
        Assert.Equal(HttpStatusCode.OK, await Send("mcp.example", null));
        Assert.Equal(HttpStatusCode.OK, await Send("mcp.example", $"http://mcp.example:{_endpoint.Port}"));
    }

    [Fact]
    public async Task OtherHost_IsRefused()
    {
        Assert.Equal(HttpStatusCode.BadRequest, await Send("other.example", null));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("mcp.example", $"http://other.example:{_endpoint.Port}"));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("mcp.example", "http://mcp.example:1"));
    }
}

public class ServerOptionsTests
{
    [Fact]
    public void Defaults_AreStdio_Loopback_Deny_30s()
    {
        var o = ServerOptions.Parse([]);
        Assert.False(o.Http);
        Assert.Equal(ServerOptions.DefaultUrl, o.EffectiveUrls);
        Assert.True(ServerOptions.IsLoopbackOnly(o.EffectiveUrls));
        Assert.Empty(o.AllowRoots);
        Assert.False(o.AllowNetwork);
        Assert.Equal(TimeSpan.FromSeconds(30), o.Timeout);
    }

    [Theory]
    [InlineData("http://127.0.0.1:3001", true)]
    [InlineData("http://localhost:3001", true)]
    [InlineData("http://[::1]:3001", true)]
    [InlineData("http://0.0.0.0:3001", false)]
    [InlineData("http://*:3001", false)]
    [InlineData("http://192.168.1.10:3001", false)]
    public void IsLoopbackOnly(string url, bool expected) => Assert.Equal(expected, ServerOptions.IsLoopbackOnly(url));

    [Fact]
    public void UnknownOption_IsIgnoredWithWarning()
    {
        var o = ServerOptions.Parse(["--some-old-flag", "--timeout", "5"]);
        Assert.Equal(TimeSpan.FromSeconds(5), o.Timeout);
        Assert.Equal(["unknown option --some-old-flag ignored"], o.Warnings);
    }

    [Theory]
    [InlineData("10000000")]
    [InlineData("2147484")]
    public void TimeoutAboveLimit_IsError(string seconds) =>
        Assert.Throws<ArgumentException>(() => ServerOptions.Parse(["--timeout", seconds]));

    [Fact]
    public async Task TimeoutAtLimit_IsAccepted_AndRuns()
    {
        var o = ServerOptions.Parse(["--timeout", "2147483"]);
        var access = new RunAccess([], false, o.Timeout);
        using var doc = System.Text.Json.JsonDocument.Parse(await T.Evaluate(T.Index, access, "1 + 1"));
        Assert.Equal("2", doc.RootElement.GetProperty("value").GetString());
    }

    [Fact]
    public void BadValueForKnownOption_IsError() =>
        Assert.Throws<ArgumentException>(() => ServerOptions.Parse(["--timeout", "x"]));

    [Fact]
    public void UrlsWithoutHttp_IsRejected() =>
        Assert.Throws<ArgumentException>(() => ServerOptions.Parse(["--urls", "http://127.0.0.1:1"]));

    [Fact]
    public void ExplicitHost_IsAllowed()
    {
        var o = ServerOptions.Parse(["--http", "--urls", "http://mcp.internal:8080"]);
        Assert.Contains("mcp.internal", o.AllowedHosts());
    }

    [Fact]
    public void Corpus_IsEmbeddedUnlessGiven()
    {
        if (Environment.GetEnvironmentVariable("XQUERY_SPEC_PATH") is null)
            Assert.Null(ServerOptions.Parse([]).CorpusPath);
        Assert.Equal("/x", ServerOptions.Parse(["--corpus", "/x"]).CorpusPath);
    }
}
