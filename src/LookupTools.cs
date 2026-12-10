using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace XQueryMcpServer;

[McpServerToolType]
public static class LookupTools
{
    internal const string VersionFilterDescription =
        "Optional XQuery version (\"1.0\", \"3.0\", \"3.1\" or \"4.0\"). Entries added in a later version are left out, " +
        "and a lookup of one reports 'not in XQuery <version> (added in <since>)'.";

    [McpServerTool(Name = "xquery_lookup_expression", Title = "Look up XQuery expression", ReadOnly = true,
        Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "Look up an XQuery expression type (e.g., 'FLWOR', 'path', 'typeswitch'). " +
        "Returns syntax, semantics, examples, and the version that added it.")]
    public static string LookupExpression(
        SpecIndex index,
        [Description("Expression name to look up (e.g., 'flwor', 'path', 'if-then-else')")] string name,
        [Description(VersionFilterDescription)] string? version = null) =>
        LookupIn(index, "expression", name, version, "Expression", "Available expressions");

    [McpServerTool(Name = "xquery_lookup_function", Title = "Look up XPath/XQuery function", ReadOnly = true,
        Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "Look up an XPath/XQuery function by name (e.g., 'fn:tokenize', 'map:merge'). " +
        "Returns signature, parameters, return type, examples, and the version that added it.")]
    public static string LookupFunction(
        SpecIndex index,
        [Description("Function name (e.g., 'fn:tokenize', 'tokenize', 'map:merge')")] string name,
        [Description(VersionFilterDescription)] string? version = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(name);
        if (BadVersion(version) is { } bad)
            return bad;

        var entries = index.LookupByCategory("function");
        var entry = index.LookupExact(name);
        if (entry is { Category: "function" })
            return FormatEntry(entry, version, fuzzyFor: null);

        var matches = entries
            .Where(e => e.Name.Contains(name.Replace(':', '-'), StringComparison.OrdinalIgnoreCase)
                && !XQueryVersions.IsNewer(e.Since, version))
            .Select(e => e.Name.Replace('-', ':'))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (matches.Count > 0)
            return $"Function '{name}' not found. Did you mean: {string.Join(", ", matches)}";

        return $"Function '{name}' not found. Use xquery_list_functions to see all available functions.";
    }

    [McpServerTool(Name = "xquery_lookup_prolog", Title = "Look up XQuery prolog declaration", ReadOnly = true,
        Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "Look up an XQuery prolog declaration (e.g., 'namespace-declaration', 'function-declaration'). " +
        "Returns syntax, examples, and the version that added it.")]
    public static string LookupProlog(
        SpecIndex index,
        [Description("Prolog declaration name (e.g., 'namespace-declaration', 'function-declaration')")] string name,
        [Description(VersionFilterDescription)] string? version = null) =>
        LookupIn(index, "prolog", name, version, "Prolog declaration", "Available declarations");

    [McpServerTool(Name = "xquery_lookup_error_code", Title = "Look up XQuery error code", ReadOnly = true,
        Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "Look up an XQuery/XPath error code (e.g., 'XPST0003', 'XPDY0002'). " +
        "Returns description, conditions, fix suggestions, and the version that defined it.")]
    public static string LookupErrorCode(
        SpecIndex index,
        [Description("Error code (e.g., 'XPST0003', 'FORG0001')")] string code,
        [Description(VersionFilterDescription)] string? version = null) =>
        LookupIn(index, "error-code", code, version, "Error code", "Available error codes");

    [McpServerTool(Name = "xquery_search", Title = "Search XQuery spec corpus", ReadOnly = true,
        Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "Search across all XQuery spec files by keyword. Returns matching entries with relevant excerpts.")]
    public static string Search(
        SpecIndex index,
        [Description("Search query — keywords or phrase")] string query,
        [Description("Maximum results to return (default 10)")] int limit = 10,
        [Description(VersionFilterDescription)] string? version = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(query);
        if (BadVersion(version) is { } bad)
            return bad;

        var results = index.Search(query, limit, version);

        if (results.Count == 0)
            return $"No results found for '{query}'.";

        var sb = new StringBuilder();
        sb.AppendLine($"Found {results.Count} result(s) for '{query}':");
        sb.AppendLine();

        foreach (var (entry, excerpt) in results)
        {
            sb.AppendLine($"## {entry.Name} ({entry.Category}{(entry.Since is null ? "" : $", since {entry.Since}")})");
            if (entry.SpecUrl != null)
                sb.AppendLine($"Spec: {entry.SpecUrl}");
            sb.AppendLine(excerpt);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    [McpServerTool(Name = "xquery_list_expressions", Title = "List XQuery expressions", ReadOnly = true,
        Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "List all XQuery expression types with one-line descriptions and the version that added each.")]
    public static string ListExpressions(
        SpecIndex index,
        [Description(VersionFilterDescription)] string? version = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (BadVersion(version) is { } bad)
            return bad;

        var entries = Visible(index.LookupByCategory("expression"), version);
        if (entries.Count == 0)
            return "No expression entries found.";

        var sb = new StringBuilder();
        sb.AppendLine(version is null ? "# XQuery Expression Types" : $"# XQuery {version} Expression Types");
        sb.AppendLine();

        foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
            sb.AppendLine($"- **{entry.Name}**{SinceTag(entry)} — {entry.Summary}");

        return sb.ToString();
    }

    [McpServerTool(Name = "xquery_list_functions", Title = "List XPath/XQuery functions", ReadOnly = true,
        Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "List all XPath/XQuery functions organized by category, with the version that added each.")]
    public static string ListFunctions(
        SpecIndex index,
        [Description(VersionFilterDescription)] string? version = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (BadVersion(version) is { } bad)
            return bad;

        var entries = Visible(index.LookupByCategory("function"), version);
        if (entries.Count == 0)
            return "No function entries found.";

        // Group by prefix (fn, map, array, etc.) based on the name
        var groups = entries
            .GroupBy(e =>
            {
                var name = e.Name;
                var dashIndex = name.IndexOf('-', StringComparison.Ordinal);
                return dashIndex > 0 ? name[..dashIndex] : "other";
            })
            .OrderBy(g => g.Key, StringComparer.Ordinal);

        var sb = new StringBuilder();
        sb.AppendLine(version is null ? "# XPath/XQuery Functions" : $"# XPath/XQuery {version} Functions");
        sb.AppendLine();

        foreach (var group in groups)
        {
            var prefix = group.Key switch
            {
                "fn" => "fn (Core Functions)",
                "map" => "map (Map Functions)",
                "array" => "array (Array Functions)",
                _ => group.Key
            };

            sb.AppendLine($"## {prefix}");
            foreach (var entry in group.OrderBy(e => e.Name, StringComparer.Ordinal))
                sb.AppendLine($"- **{QNameOf(entry)}**{SinceTag(entry)} — {entry.Summary}");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    [McpServerTool(Name = "xquery_compare_versions", Title = "Show version that added a feature", ReadOnly = true,
        Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "For a given XPath/XQuery function or expression, report which spec version introduced it " +
        "and a link to the spec. Useful for disambiguating features added in XQuery 3.1 vs 3.0 vs earlier, " +
        "and for identifying anything that is an XQuery 4.0 working-draft addition (since: \"4.0\"). " +
        "'fuzzy': true means no entry has that exact name and the closest name match is shown.")]
    public static string CompareVersions(
        SpecIndex index,
        [Description("Function or expression name (e.g., 'fn:tokenize', 'map:merge', 'fn:parse-json')")] string name)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(name);

        // Many XQuery function names contain hyphens (parse-json, deep-equal), so '-' is not a
        // namespace indicator; only ':' separates the prefix. Try the fn: form of an unprefixed
        // name as an exact match before any fuzzy match.
        var entry = index.LookupExact(name);
        if (entry == null && !name.Contains(':', StringComparison.Ordinal))
            entry = index.LookupExact("fn:" + name);
        var fuzzy = false;
        if (entry == null)
            (entry, fuzzy) = index.Find(name);

        if (entry == null)
            return JsonSerializer.Serialize(new
            {
                ok = false,
                name,
                message = $"No spec entry found for '{name}'. Try xquery_search or xquery_list_functions."
            }, XQueryErrorMapper.JsonOpts);

        return JsonSerializer.Serialize(new
        {
            ok = true,
            name = entry.Name,
            since = entry.Since,
            specUrl = string.IsNullOrEmpty(entry.SpecUrl) ? null : entry.SpecUrl,
            category = string.IsNullOrEmpty(entry.Category) ? null : entry.Category,
            fuzzy = fuzzy ? true : (bool?)null,
            message = fuzzy ? $"No entry is named '{name}'; '{entry.Name}' is the closest name match and may be the wrong entry." : null
        }, XQueryErrorMapper.JsonOpts);
    }

    [McpServerTool(Name = "xquery_find_examples", Title = "Find XQuery examples", ReadOnly = true,
        Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "Find working, curated XQuery examples for a given feature (e.g., 'flwor', 'map', 'fn:transform'). " +
        "Returns one or more example entries with full XQuery code, prose explanation, and common pitfalls. " +
        "Use this BEFORE writing XQuery — examples teach idiom in a way spec prose cannot.")]
    public static string FindExamples(
        SpecIndex index,
        [Description("Feature or topic name (e.g., 'flwor', 'window', 'try-catch')")] string topic,
        [Description(VersionFilterDescription)] string? version = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(topic);
        if (BadVersion(version) is { } bad)
            return bad;

        var examples = index.LookupByCategory("example")
            .Where(e => !XQueryVersions.IsNewer(e.Since, version))
            .Where(e => e.Name.Contains(topic, StringComparison.OrdinalIgnoreCase)
                     || (e.Content ?? "").Contains(topic, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .Select(e => new
            {
                name = e.Name,
                specUrl = string.IsNullOrEmpty(e.SpecUrl) ? null : e.SpecUrl,
                since = e.Since,
                content = e.Content
            })
            .Take(5)
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            ok = true,
            topic,
            count = examples.Length,
            examples
        }, XQueryErrorMapper.JsonOpts);
    }

    private static string LookupIn(SpecIndex index, string category, string name, string? version, string kind, string availableLabel)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(name);
        if (BadVersion(version) is { } bad)
            return bad;

        var entries = index.LookupByCategory(category);
        var entry = entries.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        string? fuzzyFor = null;
        if (entry == null)
        {
            var exact = index.LookupExact(name);
            if (exact != null)
            {
                entry = exact;
            }
            else
            {
                var (found, fuzzy) = index.Find(name);
                entry = found;
                if (fuzzy)
                    fuzzyFor = name;
            }
        }

        if (entry == null)
        {
            var available = string.Join(", ", Visible(entries, version).Select(e => e.Name).Order(StringComparer.Ordinal));
            return $"{kind} '{name}' not found. {availableLabel}: {available}";
        }

        return FormatEntry(entry, version, fuzzyFor);
    }

    /// <summary>The error text for an unknown version argument, or null.</summary>
    internal static string? BadVersion(string? version) =>
        version is null || XQueryVersions.IsKnown(version.Trim())
            ? null
            : $"Unknown XQuery version '{version}'. Use one of: {string.Join(", ", XQueryVersions.Known)}.";

    private static List<SpecEntry> Visible(IEnumerable<SpecEntry> entries, string? version) =>
        entries.Where(e => !XQueryVersions.IsNewer(e.Since, version?.Trim())).ToList();

    private static string QNameOf(SpecEntry entry) =>
        entry.Category == "function" ? entry.Name.Replace('-', ':') : entry.Name;

    private static string SinceTag(SpecEntry entry) => entry.Since is null ? "" : $" (since {entry.Since})";

    internal static string FormatEntry(SpecEntry entry, string? version, string? fuzzyFor)
    {
        var sb = new StringBuilder();
        if (fuzzyFor != null)
        {
            sb.AppendLine($"_Fuzzy match: no entry is named '{fuzzyFor}'. '{entry.Name}' is the closest name match and may be the wrong entry._");
            sb.AppendLine();
        }

        if (version != null && entry.Since != null && XQueryVersions.IsNewer(entry.Since, version.Trim()))
        {
            sb.AppendLine($"{QNameOf(entry)} is {XQueryVersions.NotIn(version.Trim(), entry.Since)}.");
            sb.AppendLine();
            sb.AppendLine($"since: {entry.Since}");
            if (entry.SpecUrl != null)
                sb.AppendLine($"Spec: {entry.SpecUrl}");
            return sb.ToString();
        }

        sb.AppendLine(entry.Content.Trim());
        sb.AppendLine();
        sb.AppendLine($"since: {entry.Since ?? "unknown"}");

        if (entry.SpecUrl != null)
            sb.AppendLine($"Spec: {entry.SpecUrl}");

        return sb.ToString();
    }
}
