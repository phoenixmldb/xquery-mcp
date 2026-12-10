using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Parser;

namespace XQueryMcpServer;

/// <summary>The XQuery versions a caller can declare, and how they compare.</summary>
public static class XQueryVersions
{
    public static IReadOnlyList<string> Known { get; } = ["1.0", "3.0", "3.1", "4.0"];

    public static bool IsKnown(string? version) => version != null && Known.Contains(version);

    /// <summary>Whether <paramref name="since"/> is newer than <paramref name="version"/>. Unknown values compare as not newer.</summary>
    public static bool IsNewer(string? since, string? version)
    {
        if (since is null || version is null)
            return false;
        var s = Rank(since);
        var v = Rank(version);
        return s >= 0 && v >= 0 && s > v;
    }

    private static int Rank(string version) => version.Trim().Trim('"') switch
    {
        "1.0" => 0,
        "3.0" => 1,
        "3.1" => 2,
        "4.0" => 3,
        _ => -1,
    };

    /// <summary>The message for an entry that a version does not have.</summary>
    public static string NotIn(string version, string since) => $"not in XQuery {version} (added in {since})";

    /// <summary>Normalises a corpus <c>since:</c> value ("3.1" with or without quotes).</summary>
    public static string? Normalize(string? since) => string.IsNullOrWhiteSpace(since) ? null : since.Trim().Trim('"');
}

/// <summary>One feature in a query that is newer than the declared version.</summary>
public sealed record VersionFinding(string Feature, string Since, int? Line, int? Column)
{
    public string Message(string version) => $"{Feature} is {XQueryVersions.NotIn(version, Since)}";
}

/// <summary>The outcome of a version check.</summary>
/// <param name="Version">The declared version on the XQuery numbering, or null when nothing declares one (no check is made).</param>
/// <param name="Source">"parameter" or "prolog".</param>
/// <param name="Findings">Features newer than <paramref name="Version"/>.</param>
/// <param name="Error">Set when the version parameter is not a known version.</param>
/// <param name="XPath">True when the check is for an XPath expression: messages then use the XPath numbering.</param>
public sealed record VersionCheck(string? Version, string? Source, IReadOnlyList<VersionFinding> Findings, string? Error, bool XPath = false)
{
    public IReadOnlyList<string> Warnings() => Findings.Select(Message).ToArray();

    /// <summary>The message for one finding, on the numbering of the checked language.</summary>
    public string Message(VersionFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (Version is null)
            return finding.Feature;
        if (!XPath)
            return finding.Message(Version);
        return $"{finding.Feature} is not in XPath {XPathVersions.FromXQuery(Version)} (added in XPath {XPathVersions.FromXQuery(finding.Since)})";
    }
}

/// <summary>
/// The XPath versions <c>xpath_evaluate</c> accepts, and their XQuery counterparts. XPath 2.0
/// is the XPath of XQuery 1.0; from 3.0 the two languages share version numbers. XPath 1.0 is
/// not accepted: it is not a subset the lint can check (its type system and function library
/// differ from XPath 2.0, not only its syntax).
/// </summary>
public static class XPathVersions
{
    public static IReadOnlyList<string> Known { get; } = ["2.0", "3.0", "3.1", "4.0"];

    /// <summary>The XQuery version with the same feature set, or null for an unknown XPath version.</summary>
    public static string? ToXQuery(string xpathVersion) => xpathVersion switch
    {
        "2.0" => "1.0",
        "3.0" or "3.1" or "4.0" => xpathVersion,
        _ => null,
    };

    /// <summary>The XPath version with the same feature set as an XQuery version.</summary>
    public static string FromXQuery(string xqueryVersion) => xqueryVersion == "1.0" ? "2.0" : xqueryVersion;
}

/// <summary>
/// Finds features in a query that are newer than the XQuery version it declares. This is a
/// lint layer over the engine, which itself accepts XQuery 4.0 whatever the prolog says.
/// </summary>
/// <remarks>
/// <para>The declared version is the <c>version</c> argument; without one, the prolog's
/// <c>xquery version "x"</c>; without that, none, and nothing is checked.</para>
/// <para>Detection reads the engine's own AST (<see cref="XQueryParserFacade"/>), so it sees
/// syntax the way the engine parsed it, not as text: a <c>||</c> inside a string literal or a
/// comment is not a finding. Each rule in <see cref="SyntaxRules"/> names the spec version that
/// added the construct. Functions are checked by QName against the spec corpus (its
/// <c>since:</c> values); a function the corpus does not hold is not checked.</para>
/// <para>The AST does not keep the fat arrow (<c>=&gt;</c>): the parser turns
/// <c>$x =&gt; f()</c> into the call <c>f($x)</c>. A call whose source text does not start with
/// its own name is therefore an arrow call (3.1), and one written with <c>=!&gt;</c> is the
/// 4.0 mapping arrow.</para>
/// <para>A function call is resolved to its namespace URI from the prolog's declarations
/// (namespace declarations, module imports, the default function namespace, EQNames) and
/// checked only in the fn, map, array and math namespaces.</para>
/// <para>The parser also builds a simple map for a function call in the last step of a
/// path (<c>$s/b/string()</c>), so "!" counts only when the node's source text holds a '!'
/// operator outside literals and comments, as for "=&gt;".</para>
/// <para>Nodes the parser adds itself (for example the <c>string-join</c> around an
/// attribute value template) carry no source location and are skipped.</para>
/// </remarks>
public static class VersionLint
{
    private static readonly Regex VersionDecl = new(
        """\A(?:\s|\(:(?:(?!:\)).)*:\))*xquery\s+version\s+(?:"([^"]*)"|'([^']*)')""",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Syntax rules: AST node type, feature name, and the spec version that added it.</summary>
    internal static readonly IReadOnlyDictionary<Type, (string Feature, string Since)> SyntaxRules =
        new Dictionary<Type, (string, string)>
        {
            // XQuery 3.0 (W3C REC 2014-04-08, "new features" list in its introduction)
            [typeof(GroupByClause)] = ("group by clause", "3.0"),
            [typeof(WindowClause)] = ("window clause", "3.0"),
            [typeof(CountClause)] = ("count clause", "3.0"),
            [typeof(TryCatchExpression)] = ("try/catch expression", "3.0"),
            [typeof(SwitchExpression)] = ("switch expression", "3.0"),
            [typeof(SimpleMapExpression)] = ("simple map operator (!)", "3.0"),
            [typeof(StringConcatExpression)] = ("string concatenation operator (||)", "3.0"),
            [typeof(InlineFunctionExpression)] = ("inline function expression", "3.0"),
            [typeof(NamedFunctionRef)] = ("named function reference (name#arity)", "3.0"),
            [typeof(DynamicFunctionCallExpression)] = ("dynamic function call", "3.0"),
            [typeof(ArgumentPlaceholder)] = ("partial function application (?)", "3.0"),
            [typeof(ContextItemDeclarationExpression)] = ("context item declaration", "3.0"),
            [typeof(DecimalFormatDeclarationExpression)] = ("decimal format declaration", "3.0"),
            // XQuery 3.1 (W3C REC 2017-03-21)
            [typeof(MapConstructor)] = ("map constructor", "3.1"),
            [typeof(ArrayConstructor)] = ("array constructor", "3.1"),
            [typeof(LookupExpression)] = ("lookup operator (?)", "3.1"),
            [typeof(UnaryLookupExpression)] = ("unary lookup operator (?)", "3.1"),
            [typeof(StringConstructorExpression)] = ("string constructor (``[...]``)", "3.1"),
            // XQuery 4.0 (W3C working draft)
            [typeof(RecordConstructorExpression)] = ("record constructor", "4.0"),
            [typeof(WhileClause)] = ("while clause", "4.0"),
            [typeof(KeywordArgument)] = ("keyword argument (name := value)", "4.0"),
        };

    private const string FnNamespace = "http://www.w3.org/2005/xpath-functions";

    /// <summary>The namespaces whose functions the corpus documents, and the corpus prefix of each.</summary>
    private static readonly Dictionary<string, string> FunctionNamespaces = new(StringComparer.Ordinal)
    {
        [FnNamespace] = "fn",
        ["http://www.w3.org/2005/xpath-functions/map"] = "map",
        ["http://www.w3.org/2005/xpath-functions/array"] = "array",
        ["http://www.w3.org/2005/xpath-functions/math"] = "math",
    };

    /// <summary>The prefixes every query has without declaring them (XQuery 3.1 section 2.1.1).</summary>
    private static readonly Dictionary<string, string> PredeclaredPrefixes = new(StringComparer.Ordinal)
    {
        ["fn"] = FnNamespace,
        ["map"] = "http://www.w3.org/2005/xpath-functions/map",
        ["array"] = "http://www.w3.org/2005/xpath-functions/array",
        ["math"] = "http://www.w3.org/2005/xpath-functions/math",
        ["local"] = "http://www.w3.org/2005/xquery-local-functions",
        ["xs"] = "http://www.w3.org/2001/XMLSchema",
    };

    /// <summary>The prefix the parser gives a "declare default function namespace" declaration.</summary>
    private const string DefaultFunctionPrefix = "##default-function";

    /// <summary>The version a query declares in its prolog, or null.</summary>
    public static string? PrologVersion(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var m = VersionDecl.Match(query);
        if (!m.Success)
            return null;
        return m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
    }

    /// <summary>Resolves the declared version and lists the features newer than it.</summary>
    public static VersionCheck Check(string query, string? version, SpecIndex index, bool xpath = false)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(index);

        if (xpath)
            return CheckXPath(query, version, index);

        string? declared;
        string? source;
        if (!string.IsNullOrWhiteSpace(version))
        {
            declared = version.Trim();
            source = "parameter";
            if (!XQueryVersions.IsKnown(declared))
                return new VersionCheck(null, source, [],
                    $"Unknown XQuery version '{version}'. Use one of: {string.Join(", ", XQueryVersions.Known)}.");
        }
        else
        {
            declared = PrologVersion(query);
            source = "prolog";
            // A prolog version the lint does not know (the engine reports XQST0031 itself) is not checked.
            if (!XQueryVersions.IsKnown(declared))
                return new VersionCheck(null, null, [], null);
        }

        return new VersionCheck(declared, source, Detect(query, index)
            .Where(f => XQueryVersions.IsNewer(f.Since, declared))
            .ToArray(), null);
    }

    private static VersionCheck CheckXPath(string expression, string? version, SpecIndex index)
    {
        // XPath has no prolog: only the argument declares a version.
        if (string.IsNullOrWhiteSpace(version))
            return new VersionCheck(null, null, [], null, XPath: true);
        var v = version.Trim();
        if (v == "1.0")
            return new VersionCheck(null, "parameter", [],
                "XPath 1.0 cannot be checked: its type system and function library differ from XPath 2.0 and later, " +
                $"so this server checks only {string.Join(", ", XPathVersions.Known)}.", XPath: true);
        var declared = XPathVersions.ToXQuery(v);
        if (declared is null)
            return new VersionCheck(null, "parameter", [],
                $"Unknown XPath version '{version}'. Use one of: {string.Join(", ", XPathVersions.Known)}.", XPath: true);
        return new VersionCheck(declared, "parameter", Detect(expression, index)
            .Where(f => XQueryVersions.IsNewer(f.Since, declared))
            .ToArray(), null, XPath: true);
    }

    /// <summary>Every versioned feature the query uses, first occurrence of each.</summary>
    public static IReadOnlyList<VersionFinding> Detect(string query, SpecIndex index)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(index);

        XQueryExpression ast;
        try
        {
            ast = new XQueryParserFacade().Parse(query);
        }
        catch (XQueryParseException)
        {
            return []; // the compile step reports the syntax error
        }

        var bindings = PrologBindings(ast);
        var findings = new List<VersionFinding>();
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);

        void Add(string feature, string since, SourceLocation? at)
        {
            if (reported.Add(feature))
                findings.Add(new VersionFinding(feature, since, at?.Line, at is null ? null : at.Column + 1));
        }

        void Visit(XQueryExpression node)
        {
            var at = node.Location;
            if (at is null)
                return; // added by the parser, not written by the user

            if (node is SimpleMapExpression)
            {
                // The parser also builds a SimpleMapExpression for a function call in the last
                // step of a path ($s/b/string()), which is XQuery 1.0. Only a written '!' counts.
                if (HasOperator(SourceText(query, at), "!"))
                    Add("simple map operator (!)", "3.0", at);
            }
            else if (SyntaxRules.TryGetValue(node.GetType(), out var rule))
            {
                Add(rule.Feature, rule.Since, at);
            }

            switch (node)
            {
                case ArrowExpression { IsThinArrow: true }:
                    Add("thin arrow operator (->)", "4.0", at);
                    break;
                case FunctionCallExpression call:
                    CheckArrow(query, call, at, Add);
                    CheckFunction(index, ResolveFunction(bindings, call.Name.Prefix, SourceText(query, at)), call.Name.LocalName, at, Add);
                    break;
                case NamedFunctionRef reference:
                    CheckFunction(index, ResolveFunction(bindings, reference.Name.Prefix, SourceText(query, at)), reference.Name.LocalName, at, Add);
                    break;
            }
        }

        // FLWOR clauses are not expressions and carry no location of their own; a clause
        // reports the location of the nearest enclosing expression that has one.
        void Walk(object? o, SourceLocation? context)
        {
            if (o is null or string || o.GetType().IsPrimitive || o.GetType().IsEnum)
                return;
            var t = o.GetType();
            if (!t.IsValueType && !seen.Add(o))
                return;
            if (o is IEnumerable items)
            {
                foreach (var item in items)
                    Walk(item, context);
                return;
            }
            if (t.Namespace != typeof(XQueryExpression).Namespace)
                return;
            if (o is XQueryExpression e)
            {
                Visit(e);
                context = e.Location ?? context;
            }
            else if (o is FlworClause && SyntaxRules.TryGetValue(t, out var clauseRule))
            {
                Add(clauseRule.Feature, clauseRule.Since, context);
            }
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length > 0 || p.Name is nameof(XQueryExpression.Location) or nameof(XQueryExpression.StaticType))
                    continue;
                object? value;
                try
                {
                    value = p.GetValue(o);
                }
                catch (TargetInvocationException)
                {
                    continue;
                }
                Walk(value, context);
            }
        }

        Walk(ast, null);
        return findings;
    }

    /// <summary>The source text of a node, or empty when its span is not usable.</summary>
    private static string SourceText(string query, SourceLocation at) =>
        at.StartIndex < 0 || at.EndIndex < at.StartIndex || at.EndIndex >= query.Length
            ? ""
            : query.Substring(at.StartIndex, at.EndIndex - at.StartIndex + 1);

    /// <summary>
    /// Whether <paramref name="text"/> holds the operator <paramref name="op"/> ("!" or "=>")
    /// outside string literals and comments. "!" does not count in "!=" or "=!>".
    /// </summary>
    internal static bool HasOperator(string text, string op)
    {
        var depth = 0; // comment nesting
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (depth > 0)
            {
                if (c == '(' && i + 1 < text.Length && text[i + 1] == ':') { depth++; i++; }
                else if (c == ':' && i + 1 < text.Length && text[i + 1] == ')') { depth--; i++; }
                continue;
            }
            if (c == '(' && i + 1 < text.Length && text[i + 1] == ':') { depth = 1; i++; continue; }
            if (c is '"' or '\'')
            {
                // A doubled quote inside a literal is an escaped quote.
                for (i++; i < text.Length; i++)
                {
                    if (text[i] != c)
                        continue;
                    if (i + 1 < text.Length && text[i + 1] == c) { i++; continue; }
                    break;
                }
                continue;
            }
            if (op == "!" && c == '!')
            {
                var next = i + 1 < text.Length ? text[i + 1] : '\0';
                var prev = i > 0 ? text[i - 1] : '\0';
                if (next != '=' && !(prev == '=' && next == '>'))
                    return true;
            }
            else if (op == "=>" && c == '=' && i + 1 < text.Length && text[i + 1] == '>')
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The prefix bindings the prolog declares, including the default function namespace.</summary>
    private static Dictionary<string, string> PrologBindings(XQueryExpression ast)
    {
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ast is ModuleExpression module)
        {
            foreach (var declaration in module.Declarations)
            {
                switch (declaration)
                {
                    case NamespaceDeclarationExpression { Prefix: { } prefix, Uri: { } uri }:
                        bindings[prefix] = uri;
                        break;
                    case ModuleImportExpression { Prefix: { Length: > 0 } prefix, NamespaceUri: { } uri }:
                        bindings[prefix] = uri;
                        break;
                }
            }
        }
        return bindings;
    }

    /// <summary>The namespace URI of a function name as written, or null when it cannot be resolved.</summary>
    private static string? ResolveFunction(Dictionary<string, string> bindings, string? prefix, string text)
    {
        var trimmed = text.TrimStart();
        if (string.IsNullOrEmpty(prefix) && trimmed.StartsWith("Q{", StringComparison.Ordinal))
        {
            var close = trimmed.IndexOf('}', StringComparison.Ordinal);
            return close < 0 ? null : trimmed[2..close].Trim();
        }
        if (string.IsNullOrEmpty(prefix))
            return bindings.TryGetValue(DefaultFunctionPrefix, out var defaultUri) ? defaultUri : FnNamespace;
        if (bindings.TryGetValue(prefix, out var uri))
            return uri;
        return PredeclaredPrefixes.GetValueOrDefault(prefix);
    }

    private static void CheckArrow(string query, FunctionCallExpression call, SourceLocation at, Action<string, string, SourceLocation?> add)
    {
        if (at.StartIndex < 0 || at.EndIndex < at.StartIndex || at.EndIndex >= query.Length)
            return;
        var text = query.AsSpan(at.StartIndex, at.EndIndex - at.StartIndex + 1).TrimStart();
        var lexical = string.IsNullOrEmpty(call.Name.Prefix) ? call.Name.LocalName : call.Name.Prefix + ":" + call.Name.LocalName;
        if (text.StartsWith(lexical, StringComparison.Ordinal) || text.StartsWith("Q{", StringComparison.Ordinal))
            return;
        if (text.ToString().Contains("=!>", StringComparison.Ordinal))
            add("mapping arrow operator (=!>)", "4.0", at);
        else if (HasOperator(text.ToString(), "=>"))
            add("arrow operator (=>)", "3.1", at);
    }

    private static void CheckFunction(SpecIndex index, string? namespaceUri, string local, SourceLocation at, Action<string, string, SourceLocation?> add)
    {
        // Only functions in the real fn, map, array and math namespaces: a user function in a
        // default function namespace of its own, or under a redeclared "map" prefix, is not one.
        if (namespaceUri is null || !FunctionNamespaces.TryGetValue(namespaceUri, out var ns))
            return;
        var entry = index.LookupExact($"{ns}-{local}");
        if (entry is null || entry.Category != "function")
            return;
        var since = XQueryVersions.Normalize(entry.Since);
        if (since != null)
            add($"{ns}:{local}", since, at);
    }
}
