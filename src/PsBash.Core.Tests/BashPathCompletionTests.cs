using Xunit;

namespace PsBash.Core.Tests;

/// <summary>
/// <see cref="BashPathCompletion"/>: readline's filename completion of the word under the caret. Oracle: bash 5 with no
/// programmable completion loaded (<c>bash --norc</c>, Tab), over a private directory tree.
/// </summary>
public sealed class BashPathCompletionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psb-complete-" + Guid.NewGuid().ToString("N"));
    private readonly string _home;

    public BashPathCompletionTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "my dir", "sub"));
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        File.WriteAllText(Path.Combine(_root, "my dir", "file.txt"), "");
        File.WriteAllText(Path.Combine(_root, "alpha.txt"), "");
        File.WriteAllText(Path.Combine(_root, "alps.txt"), "");
        File.WriteAllText(Path.Combine(_root, ".hidden"), "");
        File.WriteAllText(Path.Combine(_root, "it's"), "");
        _home = _root + "-home";
        Directory.CreateDirectory(Path.Combine(_home, "projects"));
        File.WriteAllText(Path.Combine(_home, ".profile"), "");
    }

    public void Dispose()
    {
        foreach (var dir in new[] { _root, _home })
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private BashPathCompletions? Complete(string line) => BashPathCompletion.Complete(line, line.Length, _root, _home);

    private string[] Texts(string line) => Complete(line)!.Candidates.Select(c => c.CompletionText).ToArray();

    [Fact]
    public void Absolute_DirectoryGetsATrailingSlash()
    {
        var abs = PsBash.Core.BashPath.ToShell(_root).TrimEnd('/') + "/do";
        var result = Complete("ls " + abs)!;
        Assert.Equal(3, result.ReplacementIndex);
        Assert.Equal(abs.Length, result.ReplacementLength);
        Assert.Equal([abs + "cs/"], result.Candidates.Select(c => c.CompletionText));
        Assert.True(result.Candidates[0].IsDirectory);
        Assert.Equal("docs/", result.Candidates[0].ListItemText);
    }

    [Fact]
    public void Relative_ResolvesAgainstTheGivenDirectory_AndAFileIsFollowedByASpace()
    {
        Assert.Equal(["alpha.txt ", "alps.txt "], Texts("cat al"));
        Assert.Equal(["alpha.txt "], Texts("cat alph"));
    }

    [Fact]
    public void Tilde_ExpandsToHome_AndIsKeptAsTyped()
    {
        Assert.Equal(["~/"], Texts("ls ~"));
        Assert.Equal(["~/projects/"], Texts("ls ~/pro"));
        Assert.Equal(["~/.profile "], Texts("ls ~/.p"));
    }

    [Fact]
    public void QuotedTilde_IsLiteral()
    {
        // bash expands ~ only unquoted: '~/pro' names a directory called ~ under the cwd.
        Assert.Empty(Texts("ls '~/pro"));
    }

    [Fact]
    public void Spaces_AreEscapedUnquoted_AndKeepTheQuoteTheWordStartedWith()
    {
        Assert.Equal(["my\\ dir/"], Texts("ls my"));
        Assert.Equal(["my\\ dir/file.txt ", "my\\ dir/sub/"], Texts("ls my\\ dir/"));
        Assert.Equal(["\"my dir/"], Texts("ls \"my"));
        Assert.Equal(["'my dir/"], Texts("ls 'my d"));
        Assert.Equal(["\"my dir/file.txt\" "], Texts("cat \"my dir/fi"));
        Assert.Equal(["it\\'s "], Texts("cat it"));
    }

    [Fact]
    public void DotFiles_OnlyWhenTheNameStartsWithADot()
    {
        Assert.DoesNotContain(".hidden ", Texts("ls "));
        Assert.Equal([".hidden "], Texts("ls .h"));
    }

    [Fact]
    public void NoMatch_IsAPathWithNoCandidates()
    {
        var result = Complete("ls nothing-here");
        Assert.NotNull(result);
        Assert.Empty(result!.Candidates);
    }

    [Fact]
    public void ManyMatches_AreAllOffered_InOrder_AndCappedWithTruncated()
    {
        for (int i = 0; i < 12; i++) File.WriteAllText(Path.Combine(_root, $"many{i:D2}"), "");
        var all = Complete("ls many")!;
        Assert.Equal(12, all.Candidates.Count);
        Assert.Equal(all.Candidates.Select(c => c.CompletionText).Order(StringComparer.Ordinal), all.Candidates.Select(c => c.CompletionText));
        Assert.False(all.Truncated);

        var capped = BashPathCompletion.Complete("ls many", 7, _root, _home, maxCandidates: 5)!;
        Assert.Equal(5, capped.Candidates.Count);
        Assert.True(capped.Truncated);
    }

    [Fact]
    public void Cd_OffersDirectoriesOnly()
    {
        Assert.Equal(["docs/", "my\\ dir/"], Texts("cd "));
    }

    [Theory]
    [InlineData("echo hi >al", 9)]
    [InlineData("echo hi > al", 10)]
    [InlineData("echo hi 2>al", 10)]
    [InlineData("sort <al", 6)]
    [InlineData("ls x &>al", 7)]
    public void RedirectTargets_ArePaths(string line, int index)
    {
        var result = Complete(line)!;
        Assert.Equal(index, result.ReplacementIndex);
        Assert.Equal(["alpha.txt ", "alps.txt "], result.Candidates.Select(c => c.CompletionText));
    }

    [Theory]
    [InlineData("ls a | grep x al")]
    [InlineData("true && cat al")]
    [InlineData("true; cat al")]
    [InlineData("echo $(cat al")]
    [InlineData("sudo cat al")]
    public void AfterAnyCommandWord_ArgumentsArePaths(string line)
    {
        Assert.Equal(["alpha.txt ", "alps.txt "], Texts(line));
    }

    [Fact]
    public void AssignmentAndOptionValues_CompleteAfterTheEquals()
    {
        var assign = Complete("X=al")!;
        Assert.Equal(2, assign.ReplacementIndex);
        Assert.Equal(["alpha.txt ", "alps.txt "], assign.Candidates.Select(c => c.CompletionText));
        var option = Complete("tool --file=al")!;
        Assert.Equal(12, option.ReplacementIndex);
    }

    [Theory]
    [InlineData("ech")]          // a command name: the host's command completion
    [InlineData("ls -l")]        // a flag
    [InlineData("ls $HO")]       // a variable
    [InlineData("ls ${HO")]
    [InlineData("ls a # al")]    // a comment
    [InlineData("ls a'b c")]     // a quote opened mid-word
    public void NotAPath_ReturnsNull(string line)
    {
        Assert.Null(Complete(line));
    }

    [Fact]
    public void CommandWordWithASlash_IsAPathToRun()
    {
        var texts = Texts("./");
        Assert.Contains("./docs/", texts);
        Assert.Contains("./my\\ dir/", texts);
        // In the command position a file is offered only when it can run (Unix: the execute bit).
        if (!OperatingSystem.IsWindows()) Assert.DoesNotContain("./alpha.txt ", texts);
    }
}
