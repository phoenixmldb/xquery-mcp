using System.Diagnostics;
using Xunit;

namespace XQueryMcpServer.Tests;

/// <summary>The release scripts, run with bash against a scratch git repository.</summary>
public sealed class ReleaseScriptTests : IDisposable
{
    private readonly string _repo = Directory.CreateTempSubdirectory("xqmcp-release-").FullName;

    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
            File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_repo, recursive: true);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "scripts", "check-release-train.sh")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private static (int Exit, string Output) Run(string workingDirectory, string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }

    private void Git(params string[] args)
    {
        var (exit, output) = Run(_repo, "git", args);
        Assert.True(exit == 0, output);
    }

    private void Tags(params string[] tags)
    {
        Git("init", "-q");
        Git("-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "x");
        foreach (var t in tags)
            Git("tag", t);
    }

    private string NextRelease(string train)
    {
        var (exit, output) = Run(_repo, "bash", Path.Combine(RepoRoot(), "scripts", "next-release-version.sh"), train);
        Assert.True(exit == 0, output);
        return output.Trim();
    }

    [Fact]
    public void FreeTrainTag_IsUsed()
    {
        if (OperatingSystem.IsWindows()) return;
        Tags("v3.3.0");
        Assert.Equal("3.3.1", NextRelease("3.3.1"));
    }

    [Fact]
    public void TakenTrainTag_GoesAboveTheHighestTagInTheMinor()
    {
        if (OperatingSystem.IsWindows()) return;
        // MCP-only patches 3.3.1 and 3.3.2 on engine 3.3.0, then engine 3.3.1 arrives.
        Tags("v3.3.0", "v3.3.1", "v3.3.2", "v3.4.0");
        Assert.Equal("3.3.3", NextRelease("3.3.1"));
    }

    [Fact]
    public void HigherTagInTheMinor_IsNotReleasedBelow()
    {
        if (OperatingSystem.IsWindows()) return;
        // v3.3.1 is free, but v3.3.2 exists: releasing 3.3.1 now would go backwards.
        Tags("v3.3.0", "v3.3.2");
        Assert.Equal("3.3.3", NextRelease("3.3.1"));
    }

    [Theory]
    [InlineData("3.3.01")]
    [InlineData("03.3.1")]
    [InlineData("3.03.1")]
    public void LeadingZero_IsRejected(string version)
    {
        if (OperatingSystem.IsWindows()) return;
        var root = RepoRoot();
        var (exit, output) = Run(root, "bash", Path.Combine(root, "scripts", "check-release-train.sh"), version);
        Assert.True(exit == 2, output);
    }

    [Fact]
    public void UnparseableTagInMinor_StopsWithoutPicking()
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var bad in new[] { "v3.3.07", "v3.3.5-rc.1" })
        {
            var git = Path.Combine(_repo, ".git");
            if (Directory.Exists(git))
            {
                foreach (var f in Directory.EnumerateFiles(git, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(git, recursive: true);
            }
            Tags("v3.3.0", bad);
            var (exit, output) = Run(_repo, "bash", Path.Combine(RepoRoot(), "scripts", "next-release-version.sh"), "3.3.1");
            Assert.True(exit == 2, $"{bad}: {output}");
            Assert.Contains(bad, output, StringComparison.Ordinal);
        }
    }

    private (int Exit, string Output) CheckTrain(string release, string pin)
    {
        var props = Path.Combine(_repo, "Directory.Packages.props");
        File.WriteAllText(props, $"""
            <Project><ItemGroup>
              <!-- check-pins: train-locked -->
              <PackageVersion Include="PhoenixmlDb.XQuery" Version="{pin}" />
            </ItemGroup></Project>
            """);
        return Run(_repo, "bash", Path.Combine(RepoRoot(), "scripts", "check-release-train.sh"), release, props);
    }

    [Theory]
    [InlineData("3.3.1-rc.1", "3.3.1-rc.1")]
    [InlineData("3.3.1", "3.3.01")]
    [InlineData("3.3.1", "3.3.1-rc.1")]
    [InlineData("3.3.1+build", "3.3.1")]
    public void PrereleaseOrLeadingZero_IsRejected(string release, string pin)
    {
        if (OperatingSystem.IsWindows()) return;
        var (exit, output) = CheckTrain(release, pin);
        Assert.True(exit == 2, output);
    }

    [Fact]
    public void PlainVersions_StillPass()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(0, CheckTrain("3.3.1", "3.3.0").Exit);
        Assert.Equal(0, CheckTrain("3.3.1", "3.3.1").Exit);
    }
}
