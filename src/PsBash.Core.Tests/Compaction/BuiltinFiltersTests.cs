using PsBash.Core.Runtime.Compaction;
using PsBash.Core.Runtime.Ipc;
using Xunit;

namespace PsBash.Core.Tests.Compaction;

/// <summary>
/// End-to-end behavior of the embedded built-in filters: load the real JSON resources
/// and run representative captured command output through <see cref="FilterEngine"/>.
/// These are the per-command oracle cases (Directive 1/3) for P2.
/// </summary>
[Collection(FilterLibraryCacheCollection.Name)]
public class BuiltinFiltersTests
{
    private static OutputFrame Out(string text) => new(StreamTag.Stdout, text);

    private static string Apply(string command, int exitCode, bool timedOut, IReadOnlyList<OutputFrame> frames,
        IReadOnlyList<FilterSpec>? filters = null, string? routeKey = null) =>
        FilterEngine.Apply(command, exitCode, timedOut, frames, filters, routeKey: routeKey).Text;

    // Embedded built-ins only (no user/project dirs).
    private static readonly IReadOnlyList<FilterSpec> Builtins = FilterLibrary.Load(null, null);

    [Fact]
    public void EmbeddedBuiltins_CoverExpectedCommands()
    {
        string[] expected =
        [
            "git/status", "git/push", "git/commit",
            "dotnet/build", "dotnet/test", "npm/test", "npm/run",
            "cargo/test", "cargo/build", "pytest", "docker/ps", "kubectl/get-pods",
        ];
        foreach (var name in expected)
            Assert.Contains(Builtins, f => f.Name == name);

        // What was asked for is never reduced: `git diff` once became `git diff --stat`, `git log` twenty lines.
        Assert.DoesNotContain(Builtins, f => f.Name is "git/diff" or "git/log");
    }

    [Fact]
    public void GitStatus_DropsHintsKeepsState()
    {
        var r = Apply("git status -uall", 0, false,
            [Out("On branch main\nYour branch is ahead of 'origin/main' by 2 commits.\n  (use \"git push\" to publish your local commits)\n\nnothing to commit, working tree clean\n")], Builtins);

        Assert.Equal("On branch main\nYour branch is ahead of 'origin/main' by 2 commits.\nnothing to commit, working tree clean\n", r);
    }

    [Fact]
    public void GitPush_KeepsWhereItWentAndTheServersLink()
    {
        var r = Apply("git push", 0, false,
        [
            new(StreamTag.Stderr, "Enumerating objects: 5, done.\nCounting objects: 100% (5/5), done.\n"),
            new(StreamTag.Stderr, "Writing objects: 100% (3/3), 312 bytes, done.\nremote: \n"),
            new(StreamTag.Stderr, "remote: Create a pull request for 'b' by visiting:\nremote:   https://example.org/pull/new/b\nremote: \n"),
            new(StreamTag.Stderr, "To example.org:user/repo.git\n * [new branch]      b -> b\n"),
        ], Builtins);

        Assert.Equal("remote: Create a pull request for 'b' by visiting:\nremote:   https://example.org/pull/new/b\n"
            + "To example.org:user/repo.git\n * [new branch]      b -> b\n", r);
    }

    [Fact]
    public void GitCommit_DropsModeLines_KeepsHeadlineAndCount()
    {
        var r = Apply("git commit", 0, false,
        [
            Out("[main a1b2c3d] my commit message\n"),
            Out(" 3 files changed, 10 insertions(+), 2 deletions(-)\n"),
            Out(" create mode 100644 src/new.cs\n"),
        ], Builtins);

        Assert.Contains("my commit message", r);
        Assert.Contains("3 files changed", r);
        Assert.DoesNotContain("create mode", r);
    }

    [Fact]
    public void DotnetBuild_Success_KeepsResultAndWarnings()
    {
        var r = Apply("dotnet build", 0, false,
        [
            Out("  Determining projects to restore...\n  Restored /r/a.csproj (in 1.2 sec).\n  a -> /r/bin/a.dll\n"),
            Out("/r/a.cs(3,5): warning CS0168: unused [/r/a.csproj]\n\nBuild succeeded.\n    1 Warning(s)\n    0 Error(s)\n\nTime Elapsed 00:00:03.10\n"),
        ], Builtins);

        Assert.Equal("/r/a.cs(3,5): warning CS0168: unused [/r/a.csproj]\nBuild succeeded.\n    1 Warning(s)\n    0 Error(s)\n", r);
    }

    [Fact]
    public void DotnetBuild_Failure_KeepsErrorsDropsRestoreNoise()
    {
        var frames = new List<OutputFrame>();
        for (var i = 0; i < 20; i++) frames.Add(Out("Determining projects to restore...\n"));
        frames.Add(Out("src/App.cs(42,5): error CS1002: ; expected\n"));
        frames.Add(Out("Build FAILED.\n"));

        var r = Apply("dotnet build", 1, false, frames, Builtins);

        Assert.Contains("error CS1002", r);
        Assert.Contains("Build FAILED", r);
        Assert.DoesNotContain("Determining projects", r);
    }

    [Fact]
    public void DotnetTest_KeepsFailuresAndSummary()
    {
        var r = Apply("dotnet test", 1, false,
        [
            Out(string.Concat(Enumerable.Range(0, 20).Select(i => $"  Passed Foo.Bar.Test1{i} [2 ms]\n"))),
            Out("  Failed Foo.Bar.Test2 [5 ms]\n"),
            Out("  Assert.Equal() Failure\n"),
            Out("Failed!  - Failed: 1, Passed: 1, Total: 2\n"),
        ], Builtins);

        Assert.Contains("Failed Foo.Bar.Test2", r);
        Assert.Contains("Total: 2", r);
        Assert.DoesNotContain("Passed Foo.Bar.Test1", r);
    }

    [Fact]
    public void CargoTest_KeepsFailuresDropsCompiling()
    {
        var r = Apply("cargo test", 1, false,
        [
            Out(string.Concat(Enumerable.Range(0, 20).Select(i => $"   Compiling crate{i} v1.0.92\n"))),
            Out("thread 'tests::it' panicked at src/lib.rs:18\n"),
            Out("test result: FAILED. 14 passed; 1 failed\n"),
        ], Builtins);

        Assert.Contains("panicked", r);
        Assert.Contains("test result: FAILED", r);
        Assert.DoesNotContain("Compiling", r);
    }

    [Fact]
    public void Pytest_KeepsFailuresDropsHeader()
    {
        var r = Apply("pytest", 1, false,
        [
            Out("platform linux -- Python 3.11\n"),
            Out(string.Concat(Enumerable.Range(0, 20).Select(i => $"test_math.py::test_sub{i} PASSED\n"))),
            Out("collected 5 items\n"),
            Out("test_math.py::test_add FAILED\n"),
            Out("E   assert 1 == 2\n"),
            Out("1 failed, 4 passed in 0.12s\n"),
        ], Builtins);

        Assert.Contains("FAILED", r);
        Assert.Contains("1 failed, 4 passed", r);
        Assert.DoesNotContain("platform linux", r);
    }

    [Fact]
    public void NpmTest_KeepsFailingDropsPassing()
    {
        var r = Apply("npm test", 1, false,
        [
            Out(string.Concat(Enumerable.Range(0, 20).Select(i => $"✓ adds numbers {i}\n"))),
            Out("✕ subtracts numbers\n"),
            Out("Tests: 1 failed, 1 passed\n"),
        ], Builtins);

        Assert.Contains("✕ subtracts numbers", r);
        Assert.Contains("Tests: 1 failed", r);
        Assert.DoesNotContain("adds numbers", r);
        Assert.Equal(-1, Apply("npm run list", 0, false, [Out("> app@1 list\n\none\ntwo\n")], Builtins).IndexOf('>'));
        Assert.Contains("one\ntwo\n", Apply("npm run list", 0, false, [Out("> app@1 list\n\none\ntwo\n")], Builtins));
    }

    [Fact]
    public void DockerPs_DropsHeaderRow()
    {
        var r = Apply("docker ps", 0, false,
        [
            Out("CONTAINER ID   IMAGE     STATUS\n"),
            Out("abc123         nginx     Up 2 hours\n"),
        ], Builtins);

        Assert.DoesNotContain("CONTAINER ID", r);
        Assert.Contains("nginx", r);
    }
}
