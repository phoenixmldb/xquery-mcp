using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace XQueryMcpServer.Tests;

/// <summary>
/// The MCP Registry entry (server.json) against the package it describes. A release tag rewrites
/// the version in CI (scripts/server-json.sh set), but on main the committed server.json and the
/// csproj must already agree, so a version bump that forgets one of them fails here.
/// </summary>
public sealed class ServerJsonTests
{
    private const string ServerName = "io.github.phoenixmldb/xquery-mcp";

    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "server.json")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("server.json not found above the test output");
    }

    private static JsonElement ServerJson()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "server.json")));
        return doc.RootElement.Clone();
    }

    private static string CsprojProperty(string name)
    {
        var csproj = Directory.GetFiles(Path.Combine(Root, "src"), "*.csproj").Single();
        return XDocument.Load(csproj).Descendants(name).Single().Value;
    }

    [Fact]
    public void Versions_EqualTheCsprojVersion()
    {
        var json = ServerJson();
        var version = CsprojProperty("Version");
        Assert.Equal(version, json.GetProperty("version").GetString());
        var packages = json.GetProperty("packages").EnumerateArray().ToList();
        Assert.NotEmpty(packages);
        Assert.All(packages, p => Assert.Equal(version, p.GetProperty("version").GetString()));
    }

    [Fact]
    public void NuGetEntry_NamesThisPackage()
    {
        var json = ServerJson();
        Assert.Equal(ServerName, json.GetProperty("name").GetString());
        var nuget = Assert.Single(json.GetProperty("packages").EnumerateArray(),
            p => p.GetProperty("registryType").GetString() == "nuget");
        Assert.Equal(CsprojProperty("PackageId"), nuget.GetProperty("identifier").GetString());
        Assert.Equal("https://api.nuget.org/v3/index.json", nuget.GetProperty("registryBaseUrl").GetString());
        Assert.Equal("stdio", nuget.GetProperty("transport").GetProperty("type").GetString());
    }

    [Fact]
    public void Description_FitsTheRegistryLimit()
    {
        var description = ServerJson().GetProperty("description").GetString();
        Assert.False(string.IsNullOrWhiteSpace(description));
        Assert.True(description.Length <= 100, $"description is {description.Length} characters; the registry allows 100");
    }

    [Fact]
    public void PackageTypes_AreDotnetToolAndMcpServer()
    {
        var types = CsprojProperty("PackageType").Split(';', StringSplitOptions.TrimEntries);
        Assert.Contains("DotnetTool", types);
        Assert.Contains("McpServer", types);
    }

    /// <summary>
    /// The registry's ownership test: the packed README must contain "mcp-name: &lt;name&gt;"
    /// followed by a boundary (end of line, a character that cannot be in a name, or "--&gt;").
    /// </summary>
    [Fact]
    public void Readme_CarriesTheOwnershipLine()
    {
        var readme = File.ReadAllText(Path.Combine(Root, CsprojProperty("PackageReadmeFile")));
        var token = "mcp-name: " + Regex.Escape(ServerName);
        Assert.Matches(new Regex(token + "(?:-->|[^A-Za-z0-9._/-]|$)", RegexOptions.Multiline), readme);
    }
}
