using PsBash.Core.Runtime.Compaction;
using PsBash.Core.Runtime.Ipc;
using Xunit;

namespace PsBash.Core.Tests.Compaction;

/// <summary>
/// What holds for every command (<see cref="FilterEngine"/>). REGRESSION: replaying recorded agent sessions showed that
/// the old digest dropped lines the agent used later in 12% of the calls, dropped error text of a third of the
/// failures, and made two outputs of three longer (a header, a <c>[out] </c> before every line).
/// </summary>
public class CompactionRulesTests
{
    private static OutputFrame Out(string text) => new(StreamTag.Stdout, text);
    private static OutputFrame Err(string text) => new(StreamTag.Stderr, text);
    private static string Lines(int from, int to) => string.Concat(Enumerable.Range(from, to - from + 1).Select(i => $"plain row number {i}\n"));

    private static readonly FilterSpec[] Known = [new() { Name = "t", Match = new FilterMatch { Command = "tool" } }];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ShortOutput_IsPassedOnAsItWas(int exitCode)
    {
        OutputFrame[] frames = [Out("one\n"), Err("two\n"), Out("three")];
        var r = FilterEngine.Apply("tool", exitCode, false, frames);
        Assert.Equal(frames, r.Frames);
        Assert.False(r.FailureCut);
    }

    [Fact]
    public void ASuccess_KeepsEveryLine_HoweverLong()
    {
        string text = Lines(1, 5000);
        Assert.Equal(text, FilterEngine.Apply("cat big", 0, false, [Out(text)]).Text);
    }

    [Fact]
    public void ALongFailure_KeepsItsBeginningEndAndErrorText_InOrder()
    {
        string text = Lines(1, 500) + "src/App.cs(42,5): error CS1002: ; expected\n" + Lines(501, 1000);
        var r = FilterEngine.Apply("tool", 1, false, [Out(text)], Known, maxLines: 40);

        Assert.True(r.FailureCut);
        Assert.Equal(
            Lines(1, 10) + "[488 lines left out]\n" + Lines(499, 500) + "src/App.cs(42,5): error CS1002: ; expected\n"
            + Lines(501, 506) + "[474 lines left out]\n" + Lines(981, 1000), r.Text);
    }

    /// <summary>REGRESSION: a list that read files and ended in a failed search lost lines the agent used later.</summary>
    [Theory]
    [InlineData("cat a b")]
    [InlineData("cat a; grep -n nothing b")]
    [InlineData("tool; cat a")]
    public void ALongFailure_OfNoKnownProgram_KeepsEveryLine(string command)
    {
        string text = Lines(1, 5000);
        Assert.Equal(text, FilterEngine.Apply(command, 1, false, [Out(text)], Known).Text);
    }

    [Theory]
    [InlineData("ls: cannot access 'x': No such file or directory")]
    [InlineData("bash: foo: command not found")]
    [InlineData("Permission denied")]
    [InlineData("npm ERR! code ELIFECYCLE")]
    [InlineData("ValueError: bad literal")]
    [InlineData("E       + where 3 = f()")]
    [InlineData("    at Foo.Bar() in /r/a.cs:line 12")]
    [InlineData("  ✕ subtracts numbers")]
    [InlineData("connect: connection refused")]
    [InlineData("! [rejected] main -> main (fetch first)")]
    [InlineData("error TS2304: Cannot find name 'x'.")]
    [InlineData("3 passed, 1 skipped")]
    public void ErrorText_IsNeverLeftOutOfAFailure(string line)
    {
        // Not even by a filter that keeps nothing.
        var filter = new FilterSpec { Name = "t", Match = new FilterMatch { Command = "tool" }, Skip = ["."], Keep = ["^nothing$"] };
        OutputFrame[] frames = [Out(Lines(1, 300) + line + "\n" + Lines(301, 600))];

        Assert.Contains("\n" + line + "\n", FilterEngine.Apply("tool", 1, false, frames, Known).Text);
        Assert.Contains("\n" + line + "\n", "\n" + FilterEngine.Apply("tool", 1, false, frames, [filter]).Text);
        Assert.Contains("\n" + line + "\n", FilterEngine.Apply("tool", 0, timedOut: true, frames, Known).Text);
    }

    [Fact]
    public void AllErrorLines_AreKept_PastTheLimit()
    {
        string text = string.Concat(Enumerable.Range(1, 400).Select(i => $"a.cs({i},1): error CS0103: name{i}\n")) + Lines(1, 200);
        string r = FilterEngine.Apply("tool", 1, false, [Out(text)], Known, maxLines: 40).Text;
        for (int i = 1; i <= 400; i++) Assert.Contains($"name{i}\n", r);
    }

    [Fact]
    public void ARunOfEqualLines_IsCounted_WhereThatIsShorter()
    {
        Assert.Equal("retrying the connection\n[the line above 24 more times]\ndone\n",
            FilterEngine.Apply("tool", 0, false, [.. Enumerable.Repeat(Out("retrying the connection\n"), 25), Out("done\n")]).Text);
        Assert.Equal("}\n}\n}\n", FilterEngine.Apply("cat x", 0, false, [Out("}\n}\n}\n")]).Text);
    }

    [Fact]
    public void ARun_DoesNotCrossStreams()
    {
        string same = "the very same line of text here\n";
        Assert.Equal(same + same, FilterEngine.Apply("tool", 0, false, [Out(same), Err(same)]).Text);
    }

    [Fact]
    public void ALineInSeveralFrames_IsOneLine()
    {
        OutputFrame[] pieces = [.. Enumerable.Repeat(0, 40).SelectMany(_ => new[] { Out("a line "), Out("in two pieces\n") })];
        Assert.Equal("a line in two pieces\n[the line above 39 more times]\n", FilterEngine.Apply("tool", 0, false, pieces).Text);
    }

    [Fact]
    public void EachStream_KeepsItsText()
    {
        string line = "warning: the same thing again\n";
        var r = FilterEngine.Apply("tool", 0, false, [Out("result\n"), .. Enumerable.Repeat(Err(line), 30)]);
        Assert.Equal([Out("result\n"), Err(line), Err("[the line above 29 more times]\n")], r.Frames);
    }

    [Fact]
    public void TheResult_IsNeverLongerThanTheOutput()
    {
        var filter = new FilterSpec { Name = "t", Match = new FilterMatch { Command = "tool" }, OnSuccess = "a long confirmation" };
        Assert.Equal("", FilterEngine.Apply("tool", 0, false, [], [filter]).Text);
        Assert.Equal("ok\n", FilterEngine.Apply("tool", 0, false, [Out("ok\n")], [filter]).Text);
    }
}
