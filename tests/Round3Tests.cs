using System.Reflection;
using System.Text.Json;
using XQueryMcpServer;
using Xunit;

namespace XQueryMcpServer.Tests;

/// <summary>Tests that change process-wide state (the compile gate, the reflected reader) run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SerialCollection
{
    public const string Name = "serial";
}

public class RelativeBaseUriTests
{
    [Theory]
    [InlineData("declare base-uri 'sub/'; (1, 2)")]
    [InlineData("declare base-uri 'a b c :: not a uri'; (1, 2)")]
    public async Task RelativeOrInvalidBaseUri_DoesNotThrow(string query)
    {
        using var ev = JsonDocument.Parse(await T.Evaluate(T.Index, T.Access, query));
        Assert.True(ev.RootElement.GetProperty("ok").GetBoolean(), ev.RootElement.ToString());
        Assert.Equal("12", ev.RootElement.GetProperty("value").GetString());

        using var cd = JsonDocument.Parse(await CompileTools.Compile(T.Access, query));
        using var run = JsonDocument.Parse(await T.Run(cd.RootElement.GetProperty("handle").GetString()!, null, null));
        Assert.True(run.RootElement.GetProperty("ok").GetBoolean(), run.RootElement.ToString());
    }
}

[Collection(SerialCollection.Name)]
public class CompileGateTests
{
    private static string Code(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString()!;
    }

    private static void HoldAllSlots(int count)
    {
        for (var i = 0; i < count; i++)
            Assert.True(QueryRunner.CompileGate.Slots.Wait(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task AllSlotsTaken_IsBusy_NotTimeout()
    {
        var slots = QueryRunner.CompileGate.SlotCount;
        HoldAllSlots(slots);
        try
        {
            var access = new RunAccess([], false, TimeSpan.FromSeconds(1));
            var json = await ExecutionTools.Validate(T.Index, access, "1 + 1 (: " + Guid.NewGuid().ToString("N") + " :)");
            Assert.Equal("XMCP0008", Code(json));
            Assert.Contains("server busy: all compile slots are in use; try again", json, StringComparison.Ordinal);

            var result = await ExecutionTools.Evaluate(T.Index, access, "2 + 2");
            Assert.True(result.IsError);
            Assert.Equal("XMCP0008", Code(T.Text(result)));
        }
        finally
        {
            QueryRunner.CompileGate.Slots.Release(slots);
        }
    }

    [Fact]
    public async Task WaitingQueue_IsBounded()
    {
        var slots = QueryRunner.CompileGate.SlotCount;
        HoldAllSlots(slots);
        var waiters = new List<Task<string>>();
        try
        {
            var patient = new RunAccess([], false, TimeSpan.FromSeconds(60));
            for (var i = 0; i < QueryRunner.CompileGate.MaxWaiters; i++)
                waiters.Add(ExecutionTools.Validate(T.Index, patient, $"{i} (: {Guid.NewGuid():N} :)"));
            // Let the waiters reach the gate.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (QueryRunner.CompileGate.Waiting < QueryRunner.CompileGate.MaxWaiters && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            Assert.Equal(QueryRunner.CompileGate.MaxWaiters, QueryRunner.CompileGate.Waiting);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var json = await ExecutionTools.Validate(T.Index, patient, "99 (: one too many :)");
            Assert.Equal("XMCP0008", Code(json));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
        }
        finally
        {
            QueryRunner.CompileGate.Slots.Release(slots);
        }
        foreach (var json in await Task.WhenAll(waiters))
        {
            using var doc = JsonDocument.Parse(json);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), json);
        }
    }
}

[Collection(SerialCollection.Name)]
public class ReaderFailClosedTests
{
    public static int WrongReturnType(string query, Uri? baseUri, object policy, object method) => 0;

    [Fact]
    public async Task WrongReturnType_IsTreatedAsMissing()
    {
        var saved = QueryRunner.PolicyAwareSerializationReader;
        QueryRunner.PolicyAwareSerializationReader = typeof(ReaderFailClosedTests).GetMethod(nameof(WrongReturnType), BindingFlags.Public | BindingFlags.Static);
        try
        {
            // A query that can name a parameter document is refused...
            var json = await T.Evaluate(T.Index, T.Access, "declare option output:parameter-document 'p.xml'; 1");
            using var doc = JsonDocument.Parse(json);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean(), json);
            Assert.Equal("XMCP0007", doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString());

            // ...and any other query still runs.
            using var ok = JsonDocument.Parse(await T.Evaluate(T.Index, T.Access, "1 + 1"));
            Assert.Equal("2", ok.RootElement.GetProperty("value").GetString());
        }
        finally
        {
            QueryRunner.PolicyAwareSerializationReader = saved;
        }
    }
}
