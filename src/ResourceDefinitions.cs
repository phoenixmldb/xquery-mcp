using System.ComponentModel;
using System.Linq;
using System.Text;
using ModelContextProtocol.Server;

namespace XQueryMcpServer;

[McpServerResourceType]
public static class ResourceDefinitions
{
    [McpServerResource(UriTemplate = "xquery://entries/{name}"), Description(
        "Read a single XQuery spec entry as Markdown.")]
    public static string ReadEntry(SpecIndex index, string name)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(name);
        var (entry, fuzzy) = index.Find(name);
        if (entry is null)
            return $"# Not found\n\nNo entry for `{name}` in the XQuery spec corpus.";
        return LookupTools.FormatEntry(entry, version: null, fuzzyFor: fuzzy ? name : null);
    }

    [McpServerResource(UriTemplate = "xquery://index"), Description(
        "List every spec entry as a Markdown index, organized by category.")]
    public static string ReadIndex(SpecIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        var sb = new StringBuilder("# XQuery Spec Corpus Index\n\n");
        var groups = index.All
            .GroupBy(e => e.Category ?? "uncategorized")
            .OrderBy(g => g.Key, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            sb.AppendLine($"## {group.Key}");
            sb.AppendLine();
            foreach (var entry in group.OrderBy(e => e.Name, StringComparer.Ordinal))
                sb.AppendLine($"- [{entry.Name}](xquery://entries/{entry.Name})");
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
