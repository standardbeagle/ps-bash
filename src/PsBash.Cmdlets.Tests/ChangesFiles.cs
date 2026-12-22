using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Tests that delete, rename, copy over or rewrite by a relative name. When the code under test is wrong, that name is looked
/// up in another folder, so they run only on a machine that is thrown away afterwards. The trait lets a filter leave them
/// out; the call decides, whatever the filter was. <see cref="ChangesFilesGuardTests"/> requires it.
/// </summary>
internal static class ChangesFiles
{
    public const string Category = "ChangesFiles";

    /// <summary>First statement of every test with the trait: skips except on a machine GitHub hosts.</summary>
    public static void OnlyOnGitHubsMachines()
        => Skip.IfNot(
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true"
            && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted",
            "deletes or rewrites files by a relative name: only on GitHub's own machines "
            + "(GITHUB_ACTIONS=true and RUNNER_ENVIRONMENT=github-hosted)");
}

/// <summary>Rule for <see cref="ChangesFiles"/>. Guard: PsBash.Testing.FirstCallGuard.</summary>
public class ChangesFilesGuardTests
{
    private static readonly System.Reflection.MethodInfo Gate = typeof(ChangesFiles).GetMethod(nameof(ChangesFiles.OnlyOnGitHubsMachines))!;

    [Fact]
    public void EveryTestThatChangesFiles_AsksFirstWhereItRuns()
    {
        var (checkedTests, violations) = PsBash.Testing.FirstCallGuard.Check(typeof(ChangesFilesGuardTests).Assembly, ChangesFiles.Category, Gate);
        Assert.True(violations.Count == 0, string.Join("\n", violations));
        Assert.True(checkedTests.Count >= 3, "the trait is gone from: " + string.Join(", ", checkedTests));
    }

    /// <summary>The guard sees the ways to get it wrong, a call that comes too late among them.</summary>
    [Fact]
    public void TheGuard_FindsATestThatDoesNotAskFirst()
    {
        var (_, violations) = PsBash.Testing.FirstCallGuard.Check([typeof(Wrong), typeof(WrongByClass)], ChangesFiles.Category, Gate);
        Assert.Equal(["Never", "Late", "Inherited"], violations.Select(v => v.Split(':')[0].Split('.')[^1]));
    }

    // Abstract: xunit runs none of these.
    public abstract class Wrong
    {
        [SkippableFact, Trait("Category", ChangesFiles.Category)] public void Never() => GC.KeepAlive(this);
        [SkippableFact, Trait("Category", ChangesFiles.Category)] public void Late() { GC.KeepAlive(this); ChangesFiles.OnlyOnGitHubsMachines(); }
        [SkippableFact, Trait("Category", ChangesFiles.Category)] public void Right() { ChangesFiles.OnlyOnGitHubsMachines(); GC.KeepAlive(this); }
        [Fact] public void Unmarked() => GC.KeepAlive(this);
    }

    [Trait("Category", ChangesFiles.Category)]
    public abstract class WrongByClass
    {
        [Fact] public void Inherited() => GC.KeepAlive(this);
        public void NoTest() => GC.KeepAlive(this);
    }
}
