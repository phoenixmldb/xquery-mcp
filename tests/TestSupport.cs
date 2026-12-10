using ModelContextProtocol.Protocol;
using XQueryMcpServer;
using Xunit;

namespace XQueryMcpServer.Tests;

/// <summary>Shared fixtures: the embedded corpus and the default (deny-all) run access.</summary>
internal static class T
{
    private static readonly Lazy<SpecIndex> LazyIndex = new(() => SpecIndex.LoadFromAssembly(typeof(SpecIndex).Assembly));

    public static SpecIndex Index => LazyIndex.Value;

    public static RunAccess Access => RunAccess.Default;

    /// <summary>xquery_run, returning the text of its result.</summary>
    public static async Task<string> Run(string handle, string? inputXml, string? variables, string? version = null, RunAccess? access = null)
    {
        var result = await CompileTools.Run(Index, access ?? Access, handle, inputXml, variables, version);
        return Text(result);
    }

    public static string Text(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
}
