using PhoenixmlDb.XQuery.Security;

namespace XQueryMcpServer;

/// <summary>
/// What the run tools may reach outside the request, and how long they may take.
/// </summary>
/// <remarks>
/// <para>The default refuses every file and network read: fn:doc, fn:doc-available,
/// fn:unparsed-text and its variants, fn:collection, fn:json-doc, module imports by location,
/// and schema location hints. Input given inline (the <c>inputXml</c> argument) does not need
/// a read, so it always works.</para>
/// <para><c>--allow-root &lt;dir&gt;</c> (repeatable) admits file reads and module imports from
/// under that folder only; the engine judges a path by its canonical form, so a symbolic link
/// that points out of the folder is refused. <c>--allow-network</c> admits http: and https:
/// reads and imports. No option admits writes: fn:put and the Update Facility cannot write
/// files.</para>
/// </remarks>
public sealed class RunAccess
{
    /// <summary>The default: no file or network reads, a 30-second timeout.</summary>
    public static RunAccess Default { get; } = new([], allowNetwork: false, TimeSpan.FromSeconds(ServerOptions.DefaultTimeoutSeconds));

    public RunAccess(IReadOnlyList<string> allowRoots, bool allowNetwork, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(allowRoots);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, TimeSpan.FromSeconds(ServerOptions.MaxTimeoutSeconds));
        AllowRoots = allowRoots.Select(r => ResourcePolicy.CanonicalPath(r)).ToArray();
        AllowNetwork = allowNetwork;
        Timeout = timeout;
        Policy = Build(AllowRoots, allowNetwork);
    }

    public IReadOnlyList<string> AllowRoots { get; }

    public bool AllowNetwork { get; }

    public TimeSpan Timeout { get; }

    /// <summary>The engine policy given to every compile and every run.</summary>
    public ResourcePolicy Policy { get; }

    /// <summary>Whether any option lets a run reach outside the request.</summary>
    public bool OpenWorld => AllowNetwork || AllowRoots.Count > 0;

    private static ResourcePolicy Build(IReadOnlyList<string> roots, bool allowNetwork)
    {
        // The limits are those of ResourcePolicy.ServerDefault; only the read and import rules differ.
        var b = ResourcePolicy.CreateBuilder()
            .WithMaxDocumentLoads(100)
            .WithMaxResultDocuments(10)
            .WithMaxOutputSize(10 * 1024 * 1024)
            .WithMaxUnparsedTextLoads(50);

        foreach (var root in roots)
        {
            // The engine compares canonical paths by whole segments: "/data" does not admit "/database".
            b.AllowReadFrom("file", null, root);
            b.AllowImportFrom("file", null, root);
        }

        if (allowNetwork)
        {
            foreach (var scheme in new[] { "http", "https" })
            {
                b.AllowReadFrom(scheme);
                b.AllowImportFrom(scheme);
            }
        }

        return b.Build();
    }

    /// <summary>The hint added to an engine error that a refused read caused.</summary>
    public string DeniedHint =>
        "This server reads no files and no network resources unless it is started with --allow-root <dir> " +
        "(files under that folder) or --allow-network (http and https). Pass the document inline with inputXml instead.";

    /// <summary>The message for a refused read.</summary>
    public string DeniedMessage(string uri) =>
        $"Access to '{uri}' is refused. {DeniedHint}";
}
