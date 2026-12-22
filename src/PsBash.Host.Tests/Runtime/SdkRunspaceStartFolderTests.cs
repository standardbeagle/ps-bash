using System.Reflection;
using PsBash.Host.Runtime;
using PsBash.Testing;
using Xunit;

namespace PsBash.Host.Tests.Runtime;

/// <summary>
/// A host builds spare runspaces long after its start, whatever has become of the folder the process stands in.
/// Alone in the process: the folder is the process's, and every other test would see it.
/// Oracle note (Directive 1): host-internal, no bash equivalent; hand-written asserts.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public class SdkRunspaceStartFolderTests
{
    /// <summary>First statement of every test with the trait.</summary>
    private static void OnlyOnGitHubsMachines()
        => Skip.IfNot(GitHubMachine.IsThis, "takes the process's folder away: " + GitHubMachine.OnlyThere);

    [Fact]
    public void EveryTestWithTheTrait_AsksFirstWhereItRuns()
    {
        // By reflection: a delegate to it would read as a test that can skip (SkipUsageGuard).
        var gate = typeof(SdkRunspaceStartFolderTests).GetMethod(nameof(OnlyOnGitHubsMachines), BindingFlags.NonPublic | BindingFlags.Static)!;
        var (tests, violations) = FirstCallGuard.Check(typeof(SdkRunspaceStartFolderTests).Assembly, GitHubMachine.Category, gate);
        Assert.True(violations.Count == 0, string.Join("\n", violations));
        Assert.NotEmpty(tests);
    }

    [SkippableFact]
    [Trait("Category", GitHubMachine.Category)]
    public async Task Create_WhenTheProcessHasNoReadableFolder_StillMakesARunspace()
    {
        OnlyOnGitHubsMachines();
        Skip.If(OperatingSystem.IsWindows(), "a process's folder cannot be taken away on Windows");
        string before = Environment.CurrentDirectory, own = Directory.CreateTempSubdirectory("psbash-start-").FullName;
        try
        {
            Environment.CurrentDirectory = own;
            Directory.Delete(own);
            Assert.ThrowsAny<IOException>(() => Environment.CurrentDirectory);
            await using var runspace = SdkRunspace.Create();
            Assert.NotNull(runspace);
        }
        finally { Environment.CurrentDirectory = before; }
    }
}
