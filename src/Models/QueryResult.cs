namespace XQueryMcpServer.Models;

public sealed record QueryResult(
    bool Ok,
    string? Value,
    int? Count,
    long? ElapsedMs,
    IReadOnlyList<QueryError>? Errors)
{
    /// <summary>
    /// Features the query uses that are newer than its declared XQuery version. The run tools
    /// still run such a query (the engine accepts XQuery 4.0); xquery_validate rejects it.
    /// </summary>
    public IReadOnlyList<string>? Warnings { get; init; }

    public static QueryResult Success(string? value, int? count, long? elapsedMs) =>
        new(true, value, count, elapsedMs, null);

    public static QueryResult Failure(IReadOnlyList<QueryError> errors) =>
        new(false, null, null, null, errors);
}
