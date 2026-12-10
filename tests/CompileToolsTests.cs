using System.Text.Json;
using XQueryMcpServer;
using Xunit;

namespace XQueryMcpServer.Tests;

public class CompileToolsTests
{
    [Fact]
    public async Task Compile_Then_Run_ReturnsResult()
    {
        var compileJson = await CompileTools.Compile(T.Access, "1 + 2");
        using var cd = JsonDocument.Parse(compileJson);
        Assert.True(cd.RootElement.GetProperty("ok").GetBoolean());
        var handle = cd.RootElement.GetProperty("handle").GetString()!;

        var runJson = await T.Run(handle, inputXml: null, variables: null);
        using var rd = JsonDocument.Parse(runJson);
        Assert.True(rd.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("3", rd.RootElement.GetProperty("value").GetString());
    }

    [Fact]
    public async Task Compile_Then_Run_WithExternalVariable_BindsValue()
    {
        var compileJson = await CompileTools.Compile(T.Access, "declare variable $x external; $x + 1");
        using var cd = JsonDocument.Parse(compileJson);
        var handle = cd.RootElement.GetProperty("handle").GetString()!;

        var runJson = await T.Run(handle, inputXml: null, variables: """{"x": 41}""");
        using var rd = JsonDocument.Parse(runJson);
        Assert.True(rd.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("42", rd.RootElement.GetProperty("value").GetString());
    }

    /// <summary>
    /// An integral JSON number binds as xs:integer, so ordinary arithmetic reads the way a
    /// caller expects. Bound as xs:double — which is what this did before, and what
    /// fn:parse-json does for JSON documents — the same expression yields "4.2e1": correct
    /// under the adaptive output method, and unusable as a tool result.
    /// </summary>
    [Fact]
    public async Task IntegralVariable_BindsAsInteger_NotDouble()
    {
        var compileJson = await CompileTools.Compile(T.Access, "declare variable $x external; $x + 1");
        using var cd = JsonDocument.Parse(compileJson);
        var handle = cd.RootElement.GetProperty("handle").GetString()!;

        var runJson = await T.Run(handle, inputXml: null, variables: """{"x": 41}""");
        using var rd = JsonDocument.Parse(runJson);
        Assert.Equal("42", rd.RootElement.GetProperty("value").GetString());
    }

    /// <summary>
    /// The other half of the same decision: a non-integral JSON number is still xs:double, and
    /// the exponential rendering that follows is the serialization spec working, not a defect.
    /// QT3 Serialization-adaptive-44 pins xs:double(1e0) as "1.0e0"; this test exists so the
    /// exponential form is not "fixed" the next time it looks surprising.
    /// </summary>
    [Fact]
    public async Task NonIntegralVariable_StaysDouble_AndSerializesInExponentialForm()
    {
        var compileJson = await CompileTools.Compile(T.Access, "declare variable $x external; $x + 0.5");
        using var cd = JsonDocument.Parse(compileJson);
        var handle = cd.RootElement.GetProperty("handle").GetString()!;

        var runJson = await T.Run(handle, inputXml: null, variables: """{"x": 41.5}""");
        using var rd = JsonDocument.Parse(runJson);
        var value = rd.RootElement.GetProperty("value").GetString();
        Assert.Contains("e", value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_UnknownHandle_IsToolError()
    {
        var result = await CompileTools.Run(T.Index, T.Access, "nonexistent");
        Assert.True(result.IsError);
        using var doc = JsonDocument.Parse(T.Text(result));
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        var error = doc.RootElement.GetProperty("errors")[0];
        Assert.Equal("XMCP0001", error.GetProperty("code").GetString());
        Assert.StartsWith("unknown or expired handle; call xquery_compile again", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compile_SameQuery_ReturnsSameHandle()
    {
        var a = await CompileTools.Compile(T.Access, "1 + 2");
        var b = await CompileTools.Compile(T.Access, "1 + 2");
        using var da = JsonDocument.Parse(a);
        using var db = JsonDocument.Parse(b);
        Assert.Equal(
            da.RootElement.GetProperty("handle").GetString(),
            db.RootElement.GetProperty("handle").GetString());
    }
}
