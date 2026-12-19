using PsBash.Core;
using Xunit;

namespace PsBash.Host.Tests.Shell;

/// <summary>
/// <see cref="HistorySearch"/>: the prefix search behind Up/Down with text typed and the reverse incremental search behind
/// Ctrl+R. Pure functions over an explicit list (oldest first), so hand-written asserts against readline's documented
/// behaviour (as <see cref="HistoryExpanderTests"/>): no bash oracle drives a line editor in this harness.
/// </summary>
public class HistorySearchTests
{
    private static readonly string[] Hist =
    {
        "git status",          // 0
        "ls -la",              // 1
        "git commit -m wip",   // 2
        "echo Hello",          // 3
        "git status",          // 4
        "git push",            // 5
    };

    [Fact]
    public void Prefix_Backward_FromTheBlankLine_FindsTheNewestMatch()
    {
        var m = HistorySearch.Prefix(Hist, "git", Hist.Length, HistoryDirection.Backward, "git");
        Assert.Equal(new HistoryMatch(5, "git push", 0), m);
    }

    [Fact]
    public void Prefix_Backward_Repeated_WalksOlder_SkippingWhatIsShown()
    {
        var shown = "git push";
        var at = 5;
        var seen = new List<string>();
        while (HistorySearch.Prefix(Hist, "git", at, HistoryDirection.Backward, shown) is { } m)
        {
            seen.Add(m.Command);
            (at, shown) = (m.Index, m.Command);
        }
        // Entry 0 has entry 4's text, but by then "git commit" is what is shown, so it is offered again.
        Assert.Equal(new[] { "git status", "git commit -m wip", "git status" }, seen);
    }

    [Fact]
    public void Prefix_SkipsAnEntryEqualToTheShownLine()
    {
        // Up from "git status" typed in full: every entry starting with it IS that text, so nothing new is offered.
        Assert.Null(HistorySearch.Prefix(Hist, "git status", Hist.Length, HistoryDirection.Backward, "git status"));
        Assert.Equal(4, HistorySearch.Prefix(Hist, "git status", Hist.Length, HistoryDirection.Backward, "git")!.Index);
    }

    [Fact]
    public void Prefix_Forward_WalksNewer_AndEndsWithNull()
    {
        var m = HistorySearch.Prefix(Hist, "git", 0, HistoryDirection.Forward, "git status");
        Assert.Equal(2, m!.Index);
        Assert.Null(HistorySearch.Prefix(Hist, "git", 5, HistoryDirection.Forward, "git push"));
    }

    [Fact]
    public void Prefix_NoMatch_IsNull()
        => Assert.Null(HistorySearch.Prefix(Hist, "docker", Hist.Length, HistoryDirection.Backward));

    [Fact]
    public void Prefix_IsSmartCase()
    {
        Assert.Null(HistorySearch.Prefix(Hist, "ECHO", Hist.Length, HistoryDirection.Backward));
        Assert.Equal(3, HistorySearch.Prefix(Hist, "echo h", Hist.Length, HistoryDirection.Backward)!.Index);
    }

    [Fact]
    public void Reverse_FindsTheNewestEntryContainingTheQuery_WithItsPosition()
    {
        var m = HistorySearch.Reverse(Hist, "commit", Hist.Length);
        Assert.Equal(new HistoryMatch(2, "git commit -m wip", 4), m);
    }

    [Fact]
    public void Reverse_Again_FromTheMatch_FindsOlder_SkippingTheSameCommand()
    {
        var first = HistorySearch.Reverse(Hist, "stat", Hist.Length)!;
        Assert.Equal(4, first.Index);
        // Entry 0 is the same command as the match: Ctrl+R again moves on to a different one, and there is none.
        Assert.Null(HistorySearch.Reverse(Hist, "stat", first.Index, first.Command));
        Assert.Equal(0, HistorySearch.Reverse(Hist, "stat", first.Index)!.Index);
    }

    [Fact]
    public void Reverse_EmptyQuery_MatchesNothing()
        => Assert.Null(HistorySearch.Reverse(Hist, "", Hist.Length));

    [Fact]
    public void Reverse_IsSmartCase()
    {
        Assert.Equal(3, HistorySearch.Reverse(Hist, "hello", Hist.Length)!.Index);
        Assert.Equal(3, HistorySearch.Reverse(Hist, "Hello", Hist.Length)!.Index);
        Assert.Null(HistorySearch.Reverse(Hist, "HELLO", Hist.Length));
    }

    [Fact]
    public void Searches_ClampOutOfRangeStarts()
    {
        Assert.Equal(5, HistorySearch.Prefix(Hist, "git", 99, HistoryDirection.Backward)!.Index);
        Assert.Equal(0, HistorySearch.Prefix(Hist, "git", -5, HistoryDirection.Forward)!.Index);
        Assert.Equal(5, HistorySearch.Reverse(Hist, "push", 99)!.Index);
        Assert.Null(HistorySearch.Reverse(Array.Empty<string>(), "x", 0));
    }

    [Fact]
    public void BashHistoryList_NamesTheVariableTheHistoryBuiltinReads()
        => Assert.Equal("__BashHistoryList", BashHistoryList.VariableName);
}
