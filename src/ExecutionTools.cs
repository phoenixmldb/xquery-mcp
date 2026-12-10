using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;
using PhoenixmlDb.XQuery;
using PhoenixmlDb.XQuery.Execution;
using XQueryMcpServer.Models;

namespace XQueryMcpServer;

[McpServerToolType]
public static class ExecutionTools
{
    internal const string VersionDescription =
        "Optional XQuery version: \"1.0\", \"3.0\", \"3.1\" or \"4.0\". Without it, the prolog's " +
        "'xquery version' declaration applies; without that, no version check is made.";

    [McpServerTool(Name = "xquery_evaluate", Title = "Evaluate XQuery", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false), Description(
        "Execute an XQuery expression. Optionally provide XML input and external variable bindings. " +
        "Returns a JSON result with 'ok', 'value', 'count', 'elapsedMs', or 'errors' with code+location. " +
        "When the query uses a feature newer than its declared version, it still runs and 'warnings' lists the features. " +
        "File and network reads (fn:doc, fn:unparsed-text, fn:collection, module imports by location) are refused " +
        "unless the server was started with --allow-root or --allow-network; pass input inline with inputXml.")]
    public static async Task<string> Evaluate(
        SpecIndex index,
        RunAccess access,
        [Description("XQuery expression to execute")] string query,
        [Description("Optional XML input document")] string? inputXml = null,
        [Description(
            "Optional JSON object mapping external variable local name → value, e.g. {\"name\": \"world\", \"count\": 42}. " +
            "Strings bind as xs:string, integral numbers as xs:integer, other numbers as xs:double, booleans as xs:boolean. " +
            "Only local names are supported (no namespace prefix). " +
            "Variables must be declared in the query prolog as 'declare variable $name external;'.")] string? variables = null,
        [Description(VersionDescription)] string? version = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(query);

        if (QueryRunner.CheckVariables(variables) is { } badVariables)
            return badVariables;
        var check = VersionLint.Check(query, version, index);
        if (QueryRunner.CheckVersion(check) is { } badVersion)
            return badVersion;

        // Pre-validate so syntax and static errors come back with locations.
        var (failure, compiled) = QueryRunner.Compile(query, access, cancellationToken);
        if (failure != null)
            return failure;

        // With variables, run the compiled plan so they can be bound; without, use the facade,
        // which applies the query's own serialization declarations.
        return await QueryRunner.ExecuteAsync(
            string.IsNullOrEmpty(variables)
                ? ct => QueryRunner.EvaluateAsync(query, inputXml, access, ct)
                : ct => QueryRunner.RunPlanAsync(compiled!.ExecutionPlan!, compiled.BaseUri, inputXml, variables, ct, access),
            access, check.Warnings(), cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "xquery_test", Title = "Test XQuery result", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false), Description(
        "Run a query and assert the result equals an expected value. For XML results, compares via XDocument.DeepEquals (canonical, ignores whitespace). For atomic results, compares as strings. " +
        "Returns { passed, actual?, expected?, diff? }. " +
        "Use this for red/green TDD on XQuery.")]
    public static async Task<string> Test(
        SpecIndex index,
        RunAccess access,
        [Description("XQuery expression")] string query,
        [Description("Optional XML input document")] string? inputXml,
        [Description("Expected result — XML if it parses as XML, otherwise compared as a string")] string expected,
        [Description("Optional JSON object of external variables: {\"name\": value}")] string? variables = null,
        [Description(VersionDescription)] string? version = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var evalJson = await Evaluate(index, access, query, inputXml, variables, version, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(evalJson);
        if (!doc.RootElement.GetProperty("ok").GetBoolean())
            return JsonSerializer.Serialize(new
            {
                passed = false,
                error = evalJson
            }, XQueryErrorMapper.JsonOpts);

        var actual = doc.RootElement.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "";
        bool passed;
        string? diff = null;

        try
        {
            var da = System.Xml.Linq.XDocument.Parse("<r>" + actual + "</r>",
                System.Xml.Linq.LoadOptions.None);
            var db = System.Xml.Linq.XDocument.Parse("<r>" + expected + "</r>",
                System.Xml.Linq.LoadOptions.None);
            passed = System.Xml.Linq.XNode.DeepEquals(da, db);
        }
        catch (System.Xml.XmlException)
        {
            passed = actual.Trim() == expected.Trim();
        }

        if (!passed)
            diff = SimpleDiff(actual, expected);

        string[]? warnings = doc.RootElement.TryGetProperty("warnings", out var w)
            ? w.EnumerateArray().Select(x => x.GetString() ?? "").ToArray()
            : null;
        return JsonSerializer.Serialize(new
        {
            passed,
            actual,
            expected,
            diff,
            warnings
        }, XQueryErrorMapper.JsonOpts);
    }

    private static string SimpleDiff(string a, string b)
    {
        var la = a.Split('\n');
        var lb = b.Split('\n');
        var sb = new StringBuilder();
        var max = Math.Max(la.Length, lb.Length);
        for (var i = 0; i < max; i++)
        {
            var actualLine = i < la.Length ? la[i] : "";
            var expectedLine = i < lb.Length ? lb[i] : "";
            if (actualLine != expectedLine)
            {
                sb.AppendLine($"- {expectedLine}");
                sb.AppendLine($"+ {actualLine}");
            }
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "xquery_validate", Title = "Validate XQuery", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false), Description(
        "Validate an XQuery expression without executing it. Returns a JSON result with 'ok' true on success, or 'errors' with code/line/column/snippet on failure. " +
        "When a version is declared (the 'version' argument, else the prolog's 'xquery version'), a feature newer than that version " +
        "is an error XMCP0005 that names the feature and the version that added it.")]
    public static string Validate(
        SpecIndex index,
        RunAccess access,
        [Description("XQuery expression to validate")] string query,
        [Description(VersionDescription)] string? version = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(query);

        var check = VersionLint.Check(query, version, index);
        if (QueryRunner.CheckVersion(check) is { } badVersion)
            return badVersion;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (failure, _) = QueryRunner.Compile(query, access, cancellationToken);
        sw.Stop();
        var versionErrors = QueryRunner.VersionErrors(check, query);
        if (failure != null)
        {
            if (versionErrors.Length == 0)
                return failure;
            var compileErrors = JsonSerializer.Deserialize<QueryResult>(failure, XQueryErrorMapper.JsonOpts)?.Errors ?? [];
            return QueryRunner.Serialize(QueryResult.Failure([.. compileErrors, .. versionErrors]));
        }

        if (versionErrors.Length > 0)
            return QueryRunner.Serialize(QueryResult.Failure(versionErrors));

        return QueryRunner.Serialize(QueryResult.Success(value: null, count: null, elapsedMs: sw.ElapsedMilliseconds));
    }

    [McpServerTool(Name = "xquery_explain_error", Title = "Explain XQuery error code", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false), Description(
        "Explain an XQuery/XPath error code. Returns the spec definition, common causes, and fix suggestions.")]
    public static string ExplainError(
        SpecIndex index,
        [Description("Error code to explain (e.g., 'XPST0003', 'FORG0001')")] string errorCode)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(errorCode);
        var entries = index.LookupByCategory("error-code");
        var entry = entries.FirstOrDefault(e =>
            e.Name.Equals(errorCode, StringComparison.OrdinalIgnoreCase));

        if (entry != null)
        {
            var sb = new StringBuilder();
            sb.AppendLine(entry.Content.Trim());
            if (entry.SpecUrl != null)
            {
                sb.AppendLine();
                sb.AppendLine($"Spec: {entry.SpecUrl}");
            }
            return sb.ToString();
        }

        // Provide generic guidance based on error code prefix
        var prefix = errorCode.Length >= 4 ? errorCode[..4] : errorCode;
        var guidance = prefix switch
        {
            "XPST" => "Static error — detected at compile time. Check syntax, names, and types.",
            "XPTY" => "Type error — an expression has the wrong type. Check type annotations and conversions.",
            "XPDY" => "Dynamic error — occurs during evaluation. Check runtime values and context.",
            "FORG" => "Function argument error — wrong type or value passed to a function.",
            "FODC" => "Document/collection error — problem loading or accessing a document.",
            "FOER" => "Error raised by fn:error().",
            "FOAR" => "Arithmetic error — division by zero or numeric overflow.",
            "FORX" => "Regular expression error — invalid regex pattern or flags.",
            "FOTY" => "Type error in a function — invalid argument type.",
            "XQDY" => "XQuery dynamic error — occurs during query evaluation.",
            "FOJS" => "JSON-related error — invalid JSON input or processing.",
            "FOAY" => "Array error — index out of bounds or invalid array operation.",
            _ => "Unknown error category."
        };

        return $"Error code '{errorCode}' is not in the spec database.\n\nCategory guidance: {guidance}\n\nUse xquery_search to find related information.";
    }

    [McpServerTool(Name = "xpath_evaluate", Title = "Evaluate XPath", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false), Description(
        "Evaluate an XPath expression against XML input. Returns a JSON result with 'ok', 'value', 'count', 'elapsedMs', or 'errors' with code+location. " +
        "With a version, 'warnings' lists features newer than it. File and network reads are refused unless the server allows them.")]
    public static async Task<string> EvaluateXPath(
        SpecIndex index,
        RunAccess access,
        [Description("XPath expression to evaluate")] string xpath,
        [Description("XML document to evaluate against")] string xml,
        [Description("Optional XPath version, on the XPath numbering: \"2.0\" (XPath 2.0, the level of XQuery 1.0), " +
            "\"3.0\" (XPath 3.0), \"3.1\" (XPath 3.1) or \"4.0\" (XPath 4.0 draft). \"1.0\" is refused (XMCP0006): " +
            "XPath 1.0 cannot be checked. Without a version, no check is made.")] string? version = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(xpath);

        var check = VersionLint.Check(xpath, version, index, xpath: true);
        if (QueryRunner.CheckVersion(check) is { } badVersion)
            return badVersion;

        var (failure, _) = QueryRunner.Compile(xpath, access, cancellationToken);
        if (failure != null)
            return failure;

        return await QueryRunner.ExecuteAsync(
            ct => QueryRunner.EvaluateAsync(xpath, xml, access, ct),
            access, check.Warnings(), cancellationToken).ConfigureAwait(false);
    }
}
