using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PhoenixmlDb.XQuery.Execution;

namespace XQueryMcpServer;

[McpServerToolType]
public static class CompileTools
{
    /// <summary>The most compiled queries kept at once; the oldest goes first.</summary>
    internal const int CacheCapacity = 256;

    internal const string ExpiredHandleMessage = "unknown or expired handle; call xquery_compile again";

    // A compiled query. The handle is a hash of the query text, so it names the same query in
    // every process; the plan itself lives only in this one. The cache is process-wide, not
    // per session: over HTTP a 2026-07-28 client has no session, and a legacy client's session
    // can end while its handles are still in use.
    private sealed record CachedQuery(string QueryText, ExecutionPlan Plan, string? BaseUri);

    private static readonly ConcurrentDictionary<string, CachedQuery> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> Order = new();

    /// <summary>The handle for a query text: the first 16 hex digits of its SHA-256.</summary>
    public static string HandleFor(string query) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(query)))[..16];

    /// <summary>Drops every compiled query, as a restart would. For tests.</summary>
    internal static void ClearCache()
    {
        Cache.Clear();
        Order.Clear();
    }

    [McpServerTool(Name = "xquery_compile", Title = "Compile XQuery to a handle", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false), Description(
        "Compile an XQuery expression and return a reusable handle for xquery_run. " +
        "The same query always produces the same handle (SHA256-based) — calling compile twice is idempotent. " +
        "Handles are kept in this server process only: after a restart, on another server instance, or once evicted " +
        "from the cache, xquery_run reports the handle as unknown or expired, and xquery_compile must be called again.")]
    public static async Task<string> Compile(
        RunAccess access,
        [Description("XQuery expression to compile (may include a full prolog)")] string query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(query);

        var handle = HandleFor(query);
        if (Cache.ContainsKey(handle))
            return JsonSerializer.Serialize(new { ok = true, handle }, XQueryErrorMapper.JsonOpts);

        var (failure, compiled) = await QueryRunner.CompileAsync(query, access, cancellationToken).ConfigureAwait(false);
        if (failure != null)
            return failure;

        if (Cache.TryAdd(handle, new CachedQuery(query, compiled!.ExecutionPlan!, compiled.BaseUri)))
        {
            Order.Enqueue(handle);
            while (Cache.Count > CacheCapacity && Order.TryDequeue(out var oldest))
                Cache.TryRemove(oldest, out _);
        }
        return JsonSerializer.Serialize(new { ok = true, handle }, XQueryErrorMapper.JsonOpts);
    }

    [McpServerTool(Name = "xquery_run", Title = "Run compiled XQuery", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false), Description(
        "Execute a previously compiled XQuery (from xquery_compile) against optional XML input with optional external variable bindings. " +
        "Returns the same result shape as xquery_evaluate. Each call is isolated — variable bindings do not leak between calls. " +
        "A handle this server does not hold is a tool error: \"unknown or expired handle; call xquery_compile again\".")]
    public static async Task<CallToolResult> Run(
        SpecIndex index,
        RunAccess access,
        [Description("Handle returned by xquery_compile")] string handle,
        [Description("Optional XML input document")] string? inputXml = null,
        [Description(
            "Optional JSON object mapping external variable local name → value, e.g. {\"x\": 41, \"name\": \"world\"}. " +
            "Strings bind as xs:string, integral numbers as xs:integer, other numbers as xs:double, booleans as xs:boolean. " +
            "Only local names are supported (no namespace prefix). " +
            "Variables must be declared in the query prolog as 'declare variable $name external;'.")] string? variables = null,
        [Description(ExecutionTools.VersionDescription)] string? version = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(handle);

        if (!Cache.TryGetValue(handle, out var cached))
        {
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = QueryRunner.Fail(QueryRunner.UnknownHandle, $"{ExpiredHandleMessage} (handle '{handle}')") }],
            };
        }

        if (QueryRunner.CheckVariables(variables) is { } badVariables)
            return badVariables.ToToolResult();

        var check = VersionLint.Check(cached.QueryText, version, index);
        if (QueryRunner.CheckVersion(check) is { } badVersion)
            return new RunOutcome(badVersion).ToToolResult();

        var outcome = await QueryRunner.ExecuteAsync(
            ct => QueryRunner.RunPlanAsync(cached.QueryText, cached.Plan, cached.BaseUri, inputXml, variables, ct, access),
            access, check.Warnings(), cancellationToken).ConfigureAwait(false);
        return outcome.ToToolResult();
    }
}
