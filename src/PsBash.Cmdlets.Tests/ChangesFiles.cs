using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;
using Xunit.Sdk;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Tests that delete, rename, copy over or rewrite by a relative name, or that make the folder a session is in disappear. When
/// the code under test is wrong, a relative name is looked up in another folder, so they run only on a machine that is thrown
/// away afterwards. The trait lets a filter leave them out; the call decides, whatever the filter was.
/// <see cref="ChangesFilesGuardTests"/> requires it.
/// </summary>
internal static class ChangesFiles
{
    public const string Category = PsBash.Testing.GitHubMachine.Category;

    /// <summary>First statement of every test with the trait: skips except on a machine GitHub hosts.</summary>
    public static void OnlyOnGitHubsMachines()
        => Skip.IfNot(PsBash.Testing.GitHubMachine.IsThis,
            "deletes or rewrites files by a relative name, or makes the session's folder disappear: "
            + PsBash.Testing.GitHubMachine.OnlyThere);

    // The files the cases' folders start with, and the end of such a name.
    private const string Mark = @"[""']?(?:\./)?(?:zbuild/)?(?:zf|zs\.sh|zonlya?|zprog)(?![\w./-])";

    private static readonly Regex DestroysAName = new(
        @"(?<![\w.$-])(?:rm|rmdir|mv|cp|install|dd|chmod|chown|unlink|truncate|shred|rsync)(?![\w.-])"
        + @"|\s-delete\b"
        + @"|\b(?:sed|perl)\b[^|;&]*\s(?:-\w*i|--in-place)"
        + @"|\bsed\b[^|;&]*\bw\s+" + Mark
        + @"|\b(?:gzip|gunzip|bzip2|xz)\b(?![^|;&]*\s(?:-\w*c\b|--stdout))"
        + @"|\bln\s+-\w*f"
        + @"|\btar\s+-?\w*x"
        + @"|\buniq\s+\S+\s+" + Mark
        + @"|\btee\b[^|;&<>]*\s" + Mark
        + @"|\s-(?:o|fprint)\s*" + Mark
        // The function the tests make the session's folder disappear with.
        + @"|\bGoneNow\b"
        + @"|>[>|]?\s*" + Mark, RegexOptions.Compiled);

    /// <summary>Whether <paramref name="bash"/> holds a command that deletes, renames or rewrites what a name already stands for.
    /// It reads the text only: a name in a variable is not seen.</summary>
    public static bool Destroys(string bash) => DestroysAName.IsMatch(bash);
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
        Assert.True(checkedTests.Count >= 5, "the trait is gone from: " + string.Join(", ", checkedTests));
    }

    /// <summary>The guard sees the ways to get it wrong, a call that comes too late among them.</summary>
    [Fact]
    public void TheGuard_FindsATestThatDoesNotAskFirst()
    {
        var (_, violations) = PsBash.Testing.FirstCallGuard.Check([typeof(Wrong), typeof(WrongByClass)], ChangesFiles.Category, Gate);
        Assert.Equal(["Never", "Late", "Inherited"], violations.Select(v => v.Split(':')[0].Split('.')[^1]));
    }

    /// <summary>A case that destroys what it names stands in a theory that asks first, not among those that run everywhere.</summary>
    [Fact]
    public void ACaseThatDestroys_StandsOnlyWhereTheTestAsksFirst()
    {
        var (asking, others) = (Cases(asksFirst: true), Cases(asksFirst: false));
        Assert.True(others.Count > 150 && asking.Count > 40, $"found too little: {others.Count} cases that run everywhere, {asking.Count} that ask first");
        var misplaced = others.Where(c => ChangesFiles.Destroys(c.Bash)).Select(c => $"{c.Theory}: {c.Bash}: move it to SessionDirectoryTests.Changes or AChangeLandsThere");
        Assert.True(!misplaced.Any(), string.Join("\n", misplaced));
        // The detection itself: it knows every case that is there because it destroys.
        Assert.Equal([], asking.Where(c => !ChangesFiles.Destroys(c.Bash)).Select(c => c.Bash));
    }

    [Theory]
    [InlineData("cat zf; /usr/bin/rm zf")]
    [InlineData("n=$(mv zf zo)")]
    [InlineData("sed -n -i p zf")]
    [InlineData("sed --in-place s/a/b/ zf")]
    [InlineData("gzip -9 zf")]
    [InlineData("echo x 2>> ./zf")]
    [InlineData("echo x &> \"zonly\"")]
    [InlineData("ln -sf zo zf")]
    [InlineData("find . -fprint zf")]
    [InlineData("( cd ..; GoneNow )")]
    public void Destroys_SeesIt(string bash) => Assert.True(ChangesFiles.Destroys(bash));

    [Theory]
    [InlineData("cat zf > zo; tee zo < zf")]
    [InlineData("find . -name zf -print")]
    [InlineData("gunzip -c zg.gz | sort -o zo")]
    [InlineData("sed -n p zf > zfo")]
    [InlineData("echo form farm cpu; ln zf zo")]
    public void Destroys_LeavesTheRest(string bash) => Assert.False(ChangesFiles.Destroys(bash));

    private static List<(string Theory, string Bash)> Cases(bool asksFirst)
        => (from theory in typeof(SessionDirectoryTests).GetMethods()
            where asksFirst == theory.CustomAttributes.Any(a => a.AttributeType == typeof(TraitAttribute) && a.ConstructorArguments[1].Value is ChangesFiles.Category)
            from data in theory.GetCustomAttributes<DataAttribute>()
            from row in data.GetData(theory)
            select (theory.Name, (string)row[0])).ToList();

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
