using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace XQueryMcpServer;

/// <summary>Wires the server's tools, prompts, resources and filters, for stdio and for HTTP.</summary>
public static class McpSetup
{
    /// <summary>
    /// How long a client may cache tools/list, prompts/list, resources/list,
    /// resources/templates/list and resources/read results (2026-07-28 caching hints). The
    /// corpus and the tool set are fixed for the life of the process.
    /// </summary>
    public static readonly TimeSpan CacheTimeToLive = TimeSpan.FromHours(1);

    /// <summary>The tools that run or compile a query, and so can read files or the network when allowed.</summary>
    public static readonly IReadOnlySet<string> RunTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "xquery_evaluate", "xquery_test", "xquery_run", "xquery_compile", "xquery_validate", "xpath_evaluate",
    };

    /// <summary>Registers the corpus, the run access, and the MCP server with its filters.</summary>
    public static IMcpServerBuilder AddXQueryMcp(this IServiceCollection services, SpecIndex index, RunAccess access)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(access);

        services.AddSingleton(index);
        services.AddSingleton(access);

        var assembly = typeof(McpSetup).Assembly;
        return services
            .AddMcpServer()
            .WithToolsFromAssembly(assembly)
            .WithPromptsFromAssembly(assembly)
            .WithResourcesFromAssembly(assembly)
            .WithRequestFilters(filters => filters
                .AddListToolsFilter(next => async (request, cancellationToken) =>
                {
                    var result = await next(request, cancellationToken).ConfigureAwait(false);
                    // Deterministic order, so a cached list and a fresh one compare equal.
                    var tools = result.Tools.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
                    if (access.OpenWorld)
                    {
                        // --allow-root or --allow-network lets these tools reach outside the request.
                        foreach (var tool in tools.Where(t => RunTools.Contains(t.Name)))
                        {
                            tool.Annotations ??= new ToolAnnotations();
                            tool.Annotations.OpenWorldHint = true;
                        }
                    }
                    result.Tools = tools;
                    return Cacheable(result);
                })
                .AddCallToolFilter(next => async (request, cancellationToken) =>
                {
                    // Backstop for every tool: an unexpected exception is a tool result with
                    // XMCP0009, not the SDK's generic message. Client cancellation,
                    // OutOfMemoryException and the SDK's own protocol errors still leave.
                    try
                    {
                        return await next(request, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not McpException && QueryRunner.IsUnexpected(ex, cancellationToken))
                    {
                        return QueryRunner.Unexpected(ex).ToToolResult();
                    }
                })
                .AddListPromptsFilter(next => async (request, cancellationToken) =>
                {
                    var result = await next(request, cancellationToken).ConfigureAwait(false);
                    result.Prompts = result.Prompts.OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
                    return Cacheable(result);
                })
                .AddListResourcesFilter(next => async (request, cancellationToken) =>
                {
                    var result = await next(request, cancellationToken).ConfigureAwait(false);
                    result.Resources = result.Resources.OrderBy(r => r.Uri, StringComparer.Ordinal).ToList();
                    return Cacheable(result);
                })
                .AddListResourceTemplatesFilter(next => async (request, cancellationToken) =>
                {
                    var result = await next(request, cancellationToken).ConfigureAwait(false);
                    result.ResourceTemplates = result.ResourceTemplates.OrderBy(r => r.UriTemplate, StringComparer.Ordinal).ToList();
                    return Cacheable(result);
                })
                .AddReadResourceFilter(next => async (request, cancellationToken) =>
                    Cacheable(await next(request, cancellationToken).ConfigureAwait(false))));
    }

    private static T Cacheable<T>(T result) where T : ICacheableResult
    {
        // Public: the corpus is static and the same for every caller.
        result.TimeToLive = CacheTimeToLive;
        result.CacheScope = CacheScope.Public;
        return result;
    }

    /// <summary>
    /// Builds the Streamable HTTP server. 2026-07-28 clients are served statelessly; clients that
    /// send <c>initialize</c> keep a session, on the same URL.
    /// </summary>
    public static WebApplication BuildHttpApp(ServerOptions options, SpecIndex index, RunAccess access)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Our own options are not configuration switches; give the builder none.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.WebHost.UseUrls(options.EffectiveUrls);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

        // Host header check (DNS rebinding): the default host filtering middleware reads AllowedHosts.
        var allowedHosts = options.AllowedHosts();
        builder.Configuration["AllowedHosts"] = string.Join(';', allowedHosts.Select(h => h.Trim('[', ']')).Concat(allowedHosts).Distinct(StringComparer.OrdinalIgnoreCase));

        builder.Services.AddXQueryMcp(index, access)
            .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.StatefulForInitializeClients);

        var app = builder.Build();
        app.Use(OriginCheck(allowedHosts));
        app.MapMcp();
        return app;
    }

    /// <summary>
    /// Refuses a request whose Origin is not this server (MCP Streamable HTTP: servers must
    /// validate Origin to prevent DNS rebinding). A request with no Origin (a non-browser
    /// client) passes. Otherwise the Origin must match exactly: the request's scheme, an allowed
    /// host (loopback, <c>--urls</c>, <c>--allowed-host</c>), and the port the server listens on,
    /// so a page served from another local port is refused.
    /// </summary>
    internal static Func<RequestDelegate, RequestDelegate> OriginCheck(IReadOnlyList<string> allowedHosts) => next => async context =>
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && !IsAllowedOrigin(origin, allowedHosts, context.Request.Scheme, context.Connection.LocalPort))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                error = new { code = -32600, message = $"Origin '{origin}' is not allowed." },
            }), context.RequestAborted).ConfigureAwait(false);
            return;
        }
        await next(context).ConfigureAwait(false);
    };

    internal static bool IsAllowedOrigin(string origin, IReadOnlyList<string> allowedHosts, string scheme, int port)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return false;
        if (!string.Equals(uri.Scheme, scheme, StringComparison.OrdinalIgnoreCase) || uri.Port != port)
            return false;
        var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost.Trim('[', ']')}]" : uri.IdnHost;
        return allowedHosts.Any(h => h.Equals(host, StringComparison.OrdinalIgnoreCase));
    }
}
