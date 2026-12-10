using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using XQueryMcpServer;

ServerOptions options;
try
{
    options = ServerOptions.Parse(args);
}
catch (ArgumentException ex)
{
    await Console.Error.WriteLineAsync($"[xquery-mcp] {ex.Message}");
    return 2;
}

foreach (var warning in options.Warnings)
    await Console.Error.WriteLineAsync($"[xquery-mcp] {warning}");

// The spec corpus: the embedded copy, unless --corpus (or XQUERY_SPEC_PATH) names a folder.
SpecIndex index;
if (options.CorpusPath != null)
{
    var corpus = Path.GetFullPath(options.CorpusPath);
    index = SpecIndex.Load(corpus);
    await Console.Error.WriteLineAsync($"[xquery-mcp] Loaded {index.All.Count} spec entries from {corpus}");
}
else
{
    index = SpecIndex.LoadFromAssembly(typeof(SpecIndex).Assembly);
    await Console.Error.WriteLineAsync($"[xquery-mcp] Loaded {index.All.Count} spec entries from embedded resources");
}

var access = new RunAccess(options.AllowRoots, options.AllowNetwork, options.Timeout);
await Console.Error.WriteLineAsync(
    $"[xquery-mcp] Run tools: files {(access.AllowRoots.Count == 0 ? "refused" : "under " + string.Join(", ", access.AllowRoots))}; " +
    $"network {(access.AllowNetwork ? "allowed" : "refused")}; timeout {access.Timeout.TotalSeconds:0}s");

if (options.Http)
{
    if (!ServerOptions.IsLoopbackOnly(options.EffectiveUrls))
    {
        await Console.Error.WriteLineAsync(
            $"[xquery-mcp] WARNING: {options.EffectiveUrls} is not a loopback address. Other hosts can reach this " +
            "server, and it has no authentication.");
    }

    var app = McpSetup.BuildHttpApp(options, index, access);
    await Console.Error.WriteLineAsync($"[xquery-mcp] Streamable HTTP on {options.EffectiveUrls}");
    await app.RunAsync();
    return 0;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [] });
builder.Logging.AddConsole(o =>
{
    // MCP uses stdio: log to stderr only.
    o.LogToStandardErrorThreshold = LogLevel.Trace;
});

builder.Services.AddXQueryMcp(index, access).WithStdioServerTransport();

await builder.Build().RunAsync();
return 0;
