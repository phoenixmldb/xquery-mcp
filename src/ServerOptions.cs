using System.Globalization;
using System.Net;

namespace XQueryMcpServer;

/// <summary>
/// Command-line options. The server runs over stdio unless <c>--http</c> is given.
/// </summary>
public sealed class ServerOptions
{
    /// <summary>The address the HTTP transport binds to when <c>--urls</c> is not given.</summary>
    public const string DefaultUrl = "http://127.0.0.1:3001";

    /// <summary>The run-tool timeout when <c>--timeout</c> is not given.</summary>
    public const int DefaultTimeoutSeconds = 30;

    public bool Http { get; private set; }

    /// <summary>The URLs given with <c>--urls</c> (semicolon-separated, as ASP.NET Core reads them), or null.</summary>
    public string? Urls { get; private set; }

    /// <summary>Folders the run tools may read files from (<c>--allow-root</c>, repeatable).</summary>
    public IReadOnlyList<string> AllowRoots => _allowRoots;

    /// <summary>Whether the run tools may read http: and https: resources (<c>--allow-network</c>).</summary>
    public bool AllowNetwork { get; private set; }

    public TimeSpan Timeout { get; private set; } = TimeSpan.FromSeconds(DefaultTimeoutSeconds);

    /// <summary>A corpus folder given with <c>--corpus</c> (or the older <c>--spec-path</c>), or null for the embedded corpus.</summary>
    public string? CorpusPath { get; private set; }

    private readonly List<string> _allowRoots = [];
    private readonly List<string> _warnings = [];

    /// <summary>One line per argument that was ignored, for stderr.</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>The URLs the HTTP transport binds to.</summary>
    public string EffectiveUrls => Urls ?? DefaultUrl;

    /// <summary>
    /// Parses the command line. An unknown argument is ignored with a line in <see cref="Warnings"/>;
    /// a bad value for a known option is an error.
    /// </summary>
    /// <exception cref="ArgumentException">A known option has a missing or bad value.</exception>
    public static ServerOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var o = new ServerOptions { CorpusPath = Environment.GetEnvironmentVariable("XQUERY_SPEC_PATH") };

        for (var i = 0; i < args.Count; i++)
        {
            string Value(string name) =>
                i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{name} needs a value.");

            switch (args[i])
            {
                case "--http":
                    o.Http = true;
                    break;
                case "--urls":
                    o.Urls = Value("--urls");
                    break;
                case "--allow-root":
                    var root = Value("--allow-root");
                    if (!Directory.Exists(root))
                        throw new ArgumentException($"--allow-root: folder not found: {root}");
                    o._allowRoots.Add(Path.GetFullPath(root));
                    break;
                case "--allow-network":
                    o.AllowNetwork = true;
                    break;
                case "--timeout":
                    var t = Value("--timeout");
                    if (!int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds < 1)
                        throw new ArgumentException($"--timeout needs a whole number of seconds, 1 or more; got '{t}'.");
                    o.Timeout = TimeSpan.FromSeconds(seconds);
                    break;
                case "--corpus":
                case "--spec-path":
                    o.CorpusPath = Value(args[i]);
                    break;
                default:
                    // An option this version does not know must not stop the server: older and
                    // newer client configurations keep working.
                    o._warnings.Add($"unknown option {args[i]} ignored");
                    break;
            }
        }

        if (o.Urls != null && !o.Http)
            throw new ArgumentException("--urls applies only with --http.");

        return o;
    }

    /// <summary>
    /// The host names that the HTTP transport accepts in the Host header: the loopback names,
    /// and every host that <c>--urls</c> names explicitly (a wildcard such as <c>*</c>, <c>+</c>
    /// or <c>0.0.0.0</c> adds no name).
    /// </summary>
    public IReadOnlyList<string> AllowedHosts()
    {
        var hosts = new List<string> { "localhost", "127.0.0.1", "[::1]" };
        foreach (var url in EffectiveUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var host = HostOf(url);
            if (host is null or "*" or "+" or "0.0.0.0" or "[::]")
                continue;
            if (!hosts.Contains(host, StringComparer.OrdinalIgnoreCase))
                hosts.Add(host);
        }
        return hosts;
    }

    /// <summary>Whether every URL in <paramref name="urls"/> binds a loopback address.</summary>
    public static bool IsLoopbackOnly(string urls)
    {
        ArgumentNullException.ThrowIfNull(urls);
        foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var host = HostOf(url);
            if (host is null)
                return false;
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip) || !IPAddress.IsLoopback(ip))
                return false;
        }
        return true;
    }

    private static string? HostOf(string url)
    {
        // "http://*:5000" and "http://+:5000" are not valid URIs; read the host by hand.
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return null;
        var rest = url[(schemeEnd + 3)..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        if (slash >= 0)
            rest = rest[..slash];
        if (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']', StringComparison.Ordinal);
            return close < 0 ? null : rest[..(close + 1)];
        }
        var colon = rest.LastIndexOf(':');
        return colon >= 0 ? rest[..colon] : rest;
    }
}
