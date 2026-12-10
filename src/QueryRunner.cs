using System.Text;
using System.Text.Json;
using System.Reflection;
using System.Runtime.ExceptionServices;
using ModelContextProtocol.Protocol;
using PhoenixmlDb.XQuery;
using PhoenixmlDb.XQuery.Execution;
using PhoenixmlDb.XQuery.Security;
using XQueryMcpServer.Models;

namespace XQueryMcpServer;

/// <summary>A tool's JSON result, and whether it is a tool error (bad input, unknown handle).</summary>
internal readonly record struct RunOutcome(string Json, bool IsError = false)
{
    public CallToolResult ToToolResult() => new()
    {
        IsError = IsError ? true : null,
        Content = [new TextContentBlock { Text = Json }],
    };

    public static implicit operator RunOutcome(string json) => new(json);
}

/// <summary>The bounded compile queue: a number of slots, and at most four waiters per slot.</summary>
internal sealed class CompileGate(int slots)
{
    public int SlotCount { get; } = slots;

    public int MaxWaiters { get; } = 4 * slots;

    public SemaphoreSlim Slots { get; } = new(slots, slots);

    private int _waiting;

    /// <summary>Calls waiting for a slot now.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>
    /// Takes a slot. A call that cannot get one before <paramref name="deadline"/>, or that
    /// finds the waiting queue full, gets <see cref="ServerBusyException"/>: it never started,
    /// so it is not a timeout of the call.
    /// </summary>
    /// <exception cref="OperationCanceledException">The client cancelled the request.</exception>
    public async Task EnterAsync(CancellationToken deadline, CancellationToken client)
    {
        if (Slots.Wait(0, CancellationToken.None))
            return;
        if (Interlocked.Increment(ref _waiting) > MaxWaiters)
        {
            Interlocked.Decrement(ref _waiting);
            throw new ServerBusyException();
        }
        try
        {
            await Slots.WaitAsync(deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!client.IsCancellationRequested)
        {
            throw new ServerBusyException();
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }
}

/// <summary>Every compile slot is in use and the call could not wait for one.</summary>
internal sealed class ServerBusyException() : Exception(QueryRunner.BusyMessage);

/// <summary>A failure found inside a run, which ends it with this outcome.</summary>
internal sealed class RunFailure(RunOutcome outcome) : Exception(outcome.Json)
{
    public RunOutcome Outcome { get; } = outcome;
}

/// <summary>
/// The compile and run steps every run tool shares: the resource policy, the timeout, the
/// request's cancellation, the bounded compile queue, and the version warnings.
/// </summary>
internal static class QueryRunner
{
    internal const string UnknownHandle = "XMCP0001";
    internal const string BadVariables = "XMCP0002";
    internal const string AccessRefused = "XMCP0007";
    internal const string TimedOut = "XMCP0004";
    internal const string NewerThanVersion = "XMCP0005";
    internal const string UnknownVersion = "XMCP0006";
    internal const string ServerBusy = "XMCP0008";
    internal const string UnexpectedError = "XMCP0009";
    internal const string BusyMessage = "server busy: all compile slots are in use; try again";

    /// <summary>The code for input XML that does not parse (the same code xslt-mcp uses).</summary>
    internal const string BadXml = "XML";

    /// <summary>
    /// At most this many compiles run at once. The engine does not observe cancellation while it
    /// fetches an imported module (3.3.0), so a compile that passed its deadline can keep running
    /// after its request has ended. A compile slot is released only when the compile really ends,
    /// so such compiles cannot pile up without bound.
    /// </summary>
    internal static readonly CompileGate CompileGate = new(Environment.ProcessorCount);

    /// <summary>
    /// The engine's own reader of a query's serialization options that reads a declared
    /// <c>output:parameter-document</c> under a resource policy. XQueryFacade uses it for
    /// <c>EvaluateAsync</c> with <c>ResourcePolicy</c> set; the public overloads read the
    /// document with no policy, so they are never called. Null if a later engine drops it: then a
    /// query that may declare a parameter document is refused (see <see cref="SerializationFor"/>).
    /// </summary>
    internal static MethodInfo? PolicyAwareSerializationReader { get; set; } = typeof(XQueryFacade).GetMethod(
        "DetectSerializationOptions",
        BindingFlags.NonPublic | BindingFlags.Static,
        [typeof(string), typeof(Uri), typeof(ResourcePolicy), typeof(OutputMethod)]);

    internal static string Serialize(QueryResult result) =>
        JsonSerializer.Serialize(result, XQueryErrorMapper.JsonOpts);

    internal static string Fail(string code, string message) =>
        Serialize(QueryResult.Failure([new QueryError(code, message)]));

    /// <summary>A tool error for invalid <c>variables</c> (not JSON, or not a JSON object), or null when valid.</summary>
    internal static RunOutcome? CheckVariables(string? variables)
    {
        if (string.IsNullOrEmpty(variables))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(variables);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new RunOutcome(Fail(BadVariables,
                    $"variables must be a JSON object such as {{\"name\": \"value\"}}, not a JSON {doc.RootElement.ValueKind.ToString().ToLowerInvariant()}."), IsError: true);
            return null;
        }
        catch (JsonException ex)
        {
            return new RunOutcome(Fail(BadVariables, $"Invalid variables JSON: {ex.Message}"), IsError: true);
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

    /// <summary>The timeout failure.</summary>
    internal static string TimeoutFailure(RunAccess access, string what) => Fail(TimedOut,
        $"The {what} did not finish in {access.Timeout.TotalSeconds:0} seconds and was stopped. " +
        "The server operator sets the limit with --timeout <seconds>.");

    /// <summary>
    /// Compiles under the server's policy, its timeout and the request's cancellation, through
    /// the bounded compile queue.
    /// </summary>
    /// <exception cref="OperationCanceledException">The client cancelled the request.</exception>
    internal static async Task<(string? Failure, QueryCompilationResult? Result)> CompileAsync(
        string query, RunAccess access, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(access.Timeout);
        try
        {
            return await CompileWithinAsync(query, access, cts.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (ServerBusyException)
        {
            return (Fail(ServerBusy, BusyMessage), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (TimeoutFailure(access, "compile"), null);
        }
        catch (Exception ex) when (IsUnexpected(ex, cancellationToken))
        {
            return (Unexpected(ex).Json, null);
        }
    }

    /// <summary>
    /// Compiles within a deadline the caller owns. Returns when <paramref name="token"/> is
    /// cancelled even if the engine has not stopped; the compile slot stays taken until it does.
    /// </summary>
    internal static async Task<(string? Failure, QueryCompilationResult? Result)> CompileWithinAsync(
        string query, RunAccess access, CancellationToken token, CancellationToken client, Action? onSlot = null)
    {
        await CompileGate.EnterAsync(token, client).ConfigureAwait(false);
        onSlot?.Invoke();
        Task<(string?, QueryCompilationResult?)> compile;
        try
        {
            compile = Task.Run(() => Compile(query, access, token), CancellationToken.None);
        }
        catch
        {
            CompileGate.Slots.Release();
            throw;
        }
        _ = compile.ContinueWith(static _ => CompileGate.Slots.Release(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return await compile.WaitAsync(token).ConfigureAwait(false);
    }

    private static (string? Failure, QueryCompilationResult? Result) Compile(string query, RunAccess access, CancellationToken cancellationToken)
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
            return (Fail(ErrorCodeOf(ex.ErrorCode, ex.ErrorNamespaceUri), WithHint(ex, access)), null);
        }
    }

    /// <summary>
    /// The serialization options the query's prolog declares. A declared parameter document is
    /// read by the engine under the server's policy, whatever form the declaration takes.
    /// </summary>
    private static SerializationOptions SerializationFor(string query, string? baseUri, RunAccess access)
    {
        // The compiled static base URI. A relative or invalid one (declare base-uri 'sub/' with no
        // absolute base to resolve it against) is no base at all, as for the engine.
        var staticBase = baseUri != null && Uri.TryCreate(baseUri, UriKind.Absolute, out var absolute) ? absolute : null;
        var reader = PolicyAwareSerializationReader;
        if (reader is { ReturnType: var returnType } && returnType == typeof(SerializationOptions))
        {
            try
            {
                if (reader.Invoke(null, [query, staticBase, access.Policy, OutputMethod.Adaptive]) is SerializationOptions options)
                    return options;
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null and not InvalidCastException)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
            catch (Exception ex) when (ex is InvalidCastException or ArgumentException or TargetParameterCountException or TargetInvocationException)
            {
                // A reader with another shape is treated as missing, below.
            }
        }

        // Fail closed: without the policy-aware reader, a query that can name a parameter
        // document (in any form, the local name is always written out) is refused.
        if (query.Contains("parameter-document", StringComparison.Ordinal))
            throw new RunFailure(Fail(AccessRefused,
                "This server cannot read serialization parameter documents under its access policy. " + access.DeniedHint));
        return XQueryFacade.DetectSerializationOptions(query, staticBase);
    }

    /// <summary>
    /// Runs a compiled plan against optional inline input and variables, and serializes the
    /// result with the options the query declares.
    /// </summary>
    internal static async Task<string> RunPlanAsync(
        string query, ExecutionPlan plan, string? baseUri, string? inputXml, string? variables, CancellationToken cancellationToken, RunAccess access)
    {
        var options = SerializationFor(query, baseUri, access);
        var store = new XdmDocumentStore();
        object? doc = null;
        if (!string.IsNullOrEmpty(inputXml))
        {
            try
            {
                doc = store.LoadFromString(inputXml);
            }
            catch (System.Xml.XmlException ex)
            {
                throw new RunFailure(new RunOutcome(Serialize(QueryResult.Failure([new QueryError(BadXml,
                    $"inputXml is not well-formed XML: {ex.Message}",
                    ex.LineNumber > 0 ? ex.LineNumber : null, ex.LinePosition > 0 ? ex.LinePosition : null)])), IsError: true));
            }
        }

        var engine = Engine(access, store);
        using var ctx = engine.CreateContext(
            initialContextItem: doc,
            staticBaseUri: baseUri,
            cancellationToken: cancellationToken);

        if (doc != null)
            ctx.SetExternalVariable("input", doc);

        XQueryErrorMapper.BindVariables(ctx, variables);

        var sb = new StringBuilder();
        var first = true;
        await foreach (var item in plan.ExecuteAsync(ctx).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (!first && options.ItemSeparator != null)
                sb.Append(options.ItemSeparator);
            sb.Append(XQueryResultSerializer.Serialize(item, store, options));
            first = false;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Compiles once and runs, both within one deadline (the server timeout) and the request's
    /// cancellation. Compile errors come back with their locations.
    /// </summary>
    internal static Task<RunOutcome> CompileAndRunAsync(
        string query, string? inputXml, string? variables, RunAccess access, IReadOnlyList<string> warnings, CancellationToken cancellationToken)
    {
        var started = 0;
        return ExecuteAsync(async token =>
        {
            var (failure, compiled) = await CompileWithinAsync(query, access, token, cancellationToken,
                () => Volatile.Write(ref started, 1)).ConfigureAwait(false);
            if (failure != null)
                throw new RunFailure(failure);
            return await RunPlanAsync(query, compiled!.ExecutionPlan!, compiled.BaseUri, inputXml, variables, token, access).ConfigureAwait(false);
        }, access, warnings, cancellationToken, started: () => Volatile.Read(ref started) == 1);
    }

    /// <summary>
    /// Runs <paramref name="work"/> under the server timeout and the request's cancellation, and
    /// turns its value or its error into the tool's result.
    /// </summary>
    /// <exception cref="OperationCanceledException">The client cancelled the request.</exception>
    internal static async Task<RunOutcome> ExecuteAsync(
        Func<CancellationToken, Task<string>> work,
        RunAccess access,
        IReadOnlyList<string> warnings,
        CancellationToken cancellationToken,
        Func<bool>? started = null)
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
            // A call that never got a compile slot did not start: the server is busy, it did not time out.
            if (started is not null && !started())
                return new RunOutcome(Fail(ServerBusy, BusyMessage), IsError: true);
            return TimeoutFailure(access, "query");
        }
        catch (RunFailure failure)
        {
            return failure.Outcome;
        }
        catch (ServerBusyException)
        {
            return new RunOutcome(Fail(ServerBusy, BusyMessage), IsError: true);
        }
        catch (ResourceAccessDeniedException denied)
        {
            // A refusal with no engine error code of its own.
            return Fail(AccessRefused, access.DeniedMessage(denied.Uri));
        }
        catch (XQueryRuntimeException ex)
        {
            return Fail(ErrorCodeOf(ex.ErrorCode, ex.ErrorNamespaceUri), WithHint(ex, access));
        }
        catch (PhoenixmlDb.XQuery.Functions.XQueryException ex)
        {
            return Fail(ErrorCodeOf(ex.ErrorCode, ex.ErrorNamespaceUri), WithHint(ex, access));
        }
        catch (ArgumentException ex) when (ex.ParamName == "variablesJson")
        {
            return new RunOutcome(Fail(BadVariables, ex.Message), IsError: true);
        }
        catch (Exception ex) when (IsUnexpected(ex, cancellationToken))
        {
            return Unexpected(ex);
        }
    }

    /// <summary>
    /// The error code as a result shows it: the bare local name for a standard error (the
    /// <c>err</c> namespace, or none given by the engine), else the EQName <c>Q{uri}local</c>,
    /// so fn:error with a code in a namespace of its own keeps that namespace.
    /// </summary>
    internal static string ErrorCodeOf(string? code, string? namespaceUri)
    {
        var local = string.IsNullOrEmpty(code) ? "FOER0000" : code;
        var colon = local.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0 && !local.StartsWith("Q{", StringComparison.Ordinal))
            local = local[(colon + 1)..];
        return namespaceUri is null || namespaceUri == ErrNamespace || local.StartsWith("Q{", StringComparison.Ordinal)
            ? local
            : $"Q{{{namespaceUri}}}{local}";
    }

    private const string ErrNamespace = "http://www.w3.org/2005/xqt-errors";

    /// <summary>
    /// Whether an exception is one the tools turn into XMCP0009. Only the client's cancellation
    /// and OutOfMemoryException leave a tool.
    /// </summary>
    internal static bool IsUnexpected(Exception ex, CancellationToken client) =>
        ex is not OutOfMemoryException && !(ex is OperationCanceledException && client.IsCancellationRequested);

    /// <summary>The result for an unexpected exception: XMCP0009, a tool error.</summary>
    internal static RunOutcome Unexpected(Exception ex) =>
        new(Fail(UnexpectedError, $"Unexpected error ({ex.GetType().Name}): {ex.Message}"), IsError: true);

    /// <summary>
    /// The engine reports most refusals with its own code (FODC0002 for fn:doc, FOUT1170 for
    /// fn:unparsed-text, XQST0059 for a module import). The code stays; the message gets the hint.
    /// </summary>
    private static string WithHint(Exception ex, RunAccess access) =>
        FindDenied(ex) != null || IsPolicyRefusal(ex.Message) ? ex.Message + " " + access.DeniedHint : ex.Message;

    private static bool IsPolicyRefusal(string? message) =>
        message != null && (message.Contains("Resource policy denied", StringComparison.Ordinal)
            || message.Contains("not allowed by the resource policy", StringComparison.Ordinal));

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
