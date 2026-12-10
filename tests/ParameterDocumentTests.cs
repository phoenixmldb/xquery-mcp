using System.Text.Json;
using XQueryMcpServer;
using Xunit;

namespace XQueryMcpServer.Tests;

/// <summary>
/// A serialization parameter document is a file read like any other: refused by default,
/// whatever form the declaration takes, and allowed under --allow-root.
/// </summary>
public sealed class ParameterDocumentTests : IDisposable
{
    private const string Params =
        "<output:serialization-parameters xmlns:output='http://www.w3.org/2010/xslt-xquery-serialization'>" +
        "<output:item-separator value='|'/></output:serialization-parameters>";

    private readonly string _root;
    private readonly string _file;
    private readonly string _relative;

    public ParameterDocumentTests()
    {
        _root = Directory.CreateTempSubdirectory("xqmcp-params-").FullName;
        _file = Path.Combine(_root, "params.xml");
        File.WriteAllText(_file, Params);
        // A relative location resolves against the working directory when the query has no base URI.
        _relative = $"params-{Guid.NewGuid():N}.xml";
        File.WriteAllText(Path.Combine(Environment.CurrentDirectory, _relative), Params);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        File.Delete(Path.Combine(Environment.CurrentDirectory, _relative));
    }

    private string FileUri => new Uri(_file).AbsoluteUri;

    /// <summary>Forms the engine (3.3.0) reads: every one goes through the policy.</summary>
    public static TheoryData<string> Forms() => new()
    {
        "declare option output:parameter-document '{0}'; (1, 2)",
        "declare option output:parameter-document\n\t\"{0}\"; (1, 2)",
        "declare option Q{{http://www.w3.org/2010/xslt-xquery-serialization}}parameter-document '{0}'; (1, 2)",
    };

    /// <summary>
    /// Forms the engine (3.3.0) does not recognise: another prefix bound to the serialization
    /// namespace, and a comment between the tokens. It never reads the document for them; this
    /// pins that no read happens, with or without --allow-root.
    /// </summary>
    public static TheoryData<string> IgnoredForms() => new()
    {
        "declare namespace o = 'http://www.w3.org/2010/xslt-xquery-serialization'; declare option o:parameter-document '{0}'; (1, 2)",
        "declare option output:parameter-document (: a comment :) '{0}'; (1, 2)",
    };

    private static void AssertRefused(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean(), json);
        Assert.Contains("--allow-root", json, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Refused_ByDefault(string form)
    {
        var query = string.Format(System.Globalization.CultureInfo.InvariantCulture, form, FileUri);
        AssertRefused(await T.Evaluate(T.Index, T.Access, query));
        AssertRefused(await T.Evaluate(T.Index, T.Access, "declare variable $x external; " + query, variables: """{"x": 1}"""));

        using var cd = JsonDocument.Parse(await CompileTools.Compile(T.Access, query));
        AssertRefused(await T.Run(cd.RootElement.GetProperty("handle").GetString()!, null, null));
    }

    [Fact]
    public async Task RelativeLocation_IsNotRead()
    {
        // The query has no base URI, so the engine refuses a relative location (XQST0119); it
        // does not fall back to the working directory, with or without --allow-root.
        var query = $"declare option output:parameter-document '{_relative}'; (1, 2)";
        foreach (var access in new[] { T.Access, new RunAccess([Environment.CurrentDirectory], false, TimeSpan.FromSeconds(30)) })
        {
            using var doc = JsonDocument.Parse(await T.Evaluate(T.Index, access, query));
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean(), doc.RootElement.ToString());
        }
    }

    [Theory]
    [MemberData(nameof(IgnoredForms))]
    public async Task IgnoredForms_ReadNothing(string form)
    {
        var query = string.Format(System.Globalization.CultureInfo.InvariantCulture, form, FileUri);
        foreach (var access in new[] { T.Access, new RunAccess([_root], false, TimeSpan.FromSeconds(30)) })
        {
            using var doc = JsonDocument.Parse(await T.Evaluate(T.Index, access, query));
            Assert.Equal("12", doc.RootElement.GetProperty("value").GetString());
        }
    }

    [Fact]
    public void PolicyAwareReader_IsPresent() =>
        // If an engine update removes it, queries that may name a parameter document are refused
        // (fail closed); this test makes the change visible.
        Assert.NotNull(QueryRunner.PolicyAwareSerializationReader);

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Allowed_UnderAllowRoot(string form)
    {
        var access = new RunAccess([_root], allowNetwork: false, TimeSpan.FromSeconds(30));
        var query = string.Format(System.Globalization.CultureInfo.InvariantCulture, form, FileUri);
        using var doc = JsonDocument.Parse(await T.Evaluate(T.Index, access, query));
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), doc.RootElement.ToString());
        Assert.Equal("1|2", doc.RootElement.GetProperty("value").GetString());
    }
}
