using System.Text;
using System.Text.Json;
using PhoenixmlDb.XQuery;
using PhoenixmlDb.XQuery.Execution;
using PhoenixmlDb.XQuery.Security;
using XQueryMcpServer.Models;

namespace XQueryMcpServer;

/// <summary>
/// The compile and run steps every run tool shares: the resource policy, the timeout, the
/// request's cancellation, and the version warnings.
/// </summary>
internal static class QueryRunner
{
    internal const string UnknownHandle = "XMCP0001";
    internal const string BadVariables = "XMCP0002";
    internal const string AccessRefused = "XMCP0007";
    internal const string TimedOut = "XMCP0004";
    internal const string NewerThanVersion = "XMCP0005";
    internal const string UnknownVersion = "XMCP0006";

    internal static string Serialize(QueryResult result) =>
        JsonSerializer.Serialize(result, XQueryErrorMapper.JsonOpts);

    internal static string Fail(string code, string message) =>
        Serialize(QueryResult.Failure([new QueryError(code, message)]));

    /// <summary>A failure result for invalid <c>variables</c> JSON, or null when it is valid.</summary>
    internal static string? CheckVariables(string? variables)
    {
        if (string.IsNullOrEmpty(variables))
            return null;
        try
        {
            JsonDocument.Parse(variables).Dispose();
            return null;
        }
        catch (JsonException ex)
        {
            return Fail(BadVariables, $"Invalid variables JSON: {ex.Message}");
        }
    }

    /// <summary>A failure result for an unknown <c>version</c> argument, or null.</summary>
    internal static string? CheckVersion(VersionCheck check) =>
        check.Error is null ? null : Fail(UnknownVersion, check.Error);

    /// <summary>The version findings as errors, for the validate tool.</summary>
    internal static QueryError[] VersionErrors(VersionCheck check, string query) =>
        check.Version is null
            ? []
            : check.Findings.Select(f => new QueryError(
                NewerThanVersion,
                check.Message(f),
                f.Line,
                f.Column,
                XQueryErrorMapper.SourceSnippet(query, f.Line))).ToArray();

    /// <summary>A query engine that enforces the server's resource policy.</summary>
    internal static QueryEngine Engine(RunAccess access, XdmDocumentStore? store = null) =>
        new(nodeProvider: store, documentResolver: store) { ResourcePolicy = access.Policy };

    /// <summary>
    /// Compiles under the server's policy. Returns the failure JSON, or null and the result.
    /// </summary>
    internal static (string? Failure, QueryCompilationResult? Result) Compile(string query, RunAccess access, CancellationToken cancellationToken)
    {
        try
        {
            var compile = Engine(access).Compile(query, new CompilationOptions(), cancellationToken);
            if (!compile.Success)
                return (Serialize(QueryResult.Failure(XQueryErrorMapper.AnalysisErrorsToQueryErrors(compile.Errors, query)
                    .Select(e => IsPolicyRefusal(e.Message) ? e with { Message = e.Message + " " + access.DeniedHint } : e)
                    .ToArray())), null);
            return (null, compile);
        }
        catch (PhoenixmlDb.XQuery.Parser.XQueryParseException parseEx)
        {
            return (Serialize(QueryResult.Failure(XQueryErrorMapper.ParseErrorsToQueryErrors(parseEx.Errors, query))), null);
        }
        catch (ResourceAccessDeniedException ex)
        {
            return (Fail(AccessRefused, access.DeniedMessage(ex.Uri)), null);
        }
        catch (XQueryRuntimeException ex)
        {
            return (Fail(ex.ErrorCode, WithHint(ex, access)), null);
        }
    }

    /// <summary>Runs a compiled plan against optional inline input and variables.</summary>
    internal static async Task<string> RunPlanAsync(
        ExecutionPlan plan, string? baseUri, string? inputXml, string? variables, CancellationToken cancellationToken, RunAccess access)
    {
        var store = new XdmDocumentStore();
        object? doc = null;
        if (!string.IsNullOrEmpty(inputXml))
            doc = store.LoadFromString(inputXml);

        var engine = Engine(access, store);
        using var ctx = engine.CreateContext(
            initialContextItem: doc,
            staticBaseUri: baseUri,
            cancellationToken: cancellationToken);

        if (doc != null)
            ctx.SetExternalVariable("input", doc);

        XQueryErrorMapper.BindVariables(ctx, variables);

        var sb = new StringBuilder();
        await foreach (var item in plan.ExecuteAsync(ctx).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            sb.Append(XQueryResultSerializer.Serialize(item, store));
        }
        return sb.ToString();
    }

    /// <summary>Evaluates a query with the engine facade (its serialization rules) under the policy.</summary>
    internal static Task<string> EvaluateAsync(string query, string? inputXml, RunAccess access, CancellationToken cancellationToken)
    {
        var facade = new XQueryFacade { ResourcePolicy = access.Policy };
        return facade.EvaluateAsync(query, inputXml, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="work"/> under the server timeout and the request's cancellation, and
    /// turns its value or its engine error into the tool's JSON result.
    /// </summary>
    /// <exception cref="OperationCanceledException">The client cancelled the request.</exception>
    internal static async Task<string> ExecuteAsync(
        Func<CancellationToken, Task<string>> work,
        RunAccess access,
        IReadOnlyList<string> warnings,
        CancellationToken cancellationToken)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(access.Timeout);
        try
        {
            // Task.Run: a query that never yields must not hold the request thread, and WaitAsync
            // returns at the deadline even if the engine does not check the token in time.
            var value = await Task.Run(() => work(cts.Token), cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
            sw.Stop();
            var isEmpty = string.IsNullOrEmpty(value);
            return Serialize(QueryResult.Success(
                value: isEmpty ? null : value,
                count: isEmpty ? 0 : null,
                elapsedMs: sw.ElapsedMilliseconds) with { Warnings = warnings.Count > 0 ? warnings : null });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Fail(TimedOut,
                $"The query did not finish in {access.Timeout.TotalSeconds:0} seconds and was stopped. " +
                "The server operator sets the limit with --timeout <seconds>.");
        }
        catch (ResourceAccessDeniedException denied)
        {
            // A refusal with no engine error code of its own.
            return Fail(AccessRefused, access.DeniedMessage(denied.Uri));
        }
        catch (XQueryRuntimeException ex)
        {
            return Fail(ex.ErrorCode, WithHint(ex, access));
        }
        catch (PhoenixmlDb.XQuery.Functions.XQueryException ex)
        {
            return Fail(ex.ErrorCode, WithHint(ex, access));
        }
    }

    /// <summary>
    /// The engine reports most refusals with its own code (FODC0002 for fn:doc, FOUT1170 for
    /// fn:unparsed-text, XQST0059 for a module import). The code stays; the message gets the hint.
    /// </summary>
    private static string WithHint(Exception ex, RunAccess access) =>
        FindDenied(ex) != null || IsPolicyRefusal(ex.Message) ? ex.Message + " " + access.DeniedHint : ex.Message;

    private static bool IsPolicyRefusal(string? message) =>
        message != null && message.Contains("Resource policy denied", StringComparison.Ordinal);

    private static ResourceAccessDeniedException? FindDenied(Exception? ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is ResourceAccessDeniedException denied)
                return denied;
        }
        return null;
    }
}
