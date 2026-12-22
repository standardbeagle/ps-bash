using PsBash.Spec;

namespace PsBash.Spec.Tests;

/// <summary>
/// Expected output never becomes script. REGRESSION: upstream's numbered headings (<c>## BUG-2 dash STDOUT:</c>) were
/// unknown to the reader, which dropped the heading and kept its lines as commands; 25 imported cases ran them, one of
/// them a line <c>n</c>. Oracle note (qa-rubric Directive 1): the file format is ps-bash's own; there is no bash side.
/// </summary>
public class SpecReaderRefusesLeaksTests
{
    private static SpecCase One(string text) => Assert.Single(SpecParser.Parse("t.spec.sh", text).Cases);
    private static SpecFormatException Refused(string text) => Assert.Throws<SpecFormatException>(() => SpecParser.Parse("t.spec.sh", text));

    [Theory]
    [InlineData("BUG-2 dash/mksh")]
    [InlineData("OK-3 zsh")]
    [InlineData("N-I ash")]
    public void NumberedBlockForAnotherShell_IsLeftOut_AndTheScriptStaysAsWritten(string heading)
    {
        var c = One($"#### c\necho hi\n## STDOUT:\nhi\n## END\n\n# a comment between blocks\n## {heading} STDOUT:\nn\n0a\n## END\n");
        Assert.Equal("echo hi\n", c.Script);
        Assert.Equal("hi\n", c.Primary.Stdout);
        Assert.Empty(c.Alternatives);
    }

    [Fact]
    public void NumberedBlockForBash_IsAnAcceptedAnswer()
        => Assert.Equal("ho\n", Assert.Single(One("#### c\necho hi\n## STDOUT:\nhi\n## END\n## OK-2 osh/bash STDOUT:\nho\n## END\n").Alternatives).Stdout);

    [Fact]
    public void LineAfterTheFirstDirective_IsRefused_NamingFileLineAndCase()
    {
        var ex = Refused("#### c\necho hi\n## stdout: hi\nn\n");
        Assert.Contains("t.spec.sh:4", ex.Message);
        Assert.Contains("'c'", ex.Message);
    }

    [Theory]
    [InlineData("#### c\necho hi\n## WHAT bash STDOUT:\nn\n## END\n")]   // a block the reader does not know
    [InlineData("#### c\necho hi\n## STDOUT:\nhi\n")]                      // no ## END
    [InlineData("#### c\necho hi\n## BUG-2 dash STDOUT:\nhi\n")]
    public void UnknownOrUnfinishedBlock_IsRefused(string text) => Refused(text);

    // What a leak looks like once it is written into the script: the last lines of cases the corpus really had.
    [Theory]
    [InlineData("argv.py x\n['abc']", "")]
    [InlineData("argv.py $*\n[]", "")]
    [InlineData("f1 global\n[global,local,(unset)] v: (unset)", "")]
    [InlineData("echo -n $x | od\n  0a", "")]
    [InlineData("echo $?\n0\n127", "127\\n")]
    [InlineData("for x in a; do echo $x; done\necho --\na\n--\n# comment", "a\\n--\\n")]
    public void ScriptEndingInOutput_IsRefused(string script, string stdout)
        => Assert.Contains("expected output", Refused($"#### c\n{script}\n## stdout-json: \"{stdout}\"\n").Message);

    [Theory]
    [InlineData("func-name.ext ( ) { echo func-name.ext; }\nfunc-name.ext", "func-name.ext")]
    [InlineData("show() { echo show; }\nshow", "show")]
    [InlineData("echo 'trap | cat'\ntrap | cat", "trap | cat")]
    [InlineData("[ -n x ]", "")]
    [InlineData("[[ a == a ]]", "")]
    public void ScriptEndingInACommand_IsRead(string script, string stdout)
        => Assert.Equal(script + "\n", One($"#### c\n{script}\n## stdout: {stdout}\n").Script);
}

/// <summary>A mark covers the systems it names, says who owns it, and covers only the failure it describes.</summary>
public class SpecKnownGapTests
{
    private const string Text = "#### c\necho hi\n## stdout: bash\n## status: 0\n"
        + "## XFAIL ps-bash@linux,macos gap-x owner=someone it is known\n## NOW ps-bash@linux,macos {\"status\":0,\"stdout\":\"ours\\n\"}\n";

    private static CaseResult Ran(string system, string stdout, int status = 0)
        => SpecRunner.Judge(Assert.Single(SpecRunner.For(SpecParser.Parse("t", Text), system).Cases), new ExecResult(status, stdout, ""));

    [Fact]
    public void Mark_CoversOnlyTheSystemsItNames()
    {
        Assert.Equal(Verdict.XFail, Ran("linux", "ours\n").Verdict);
        Assert.Equal(Verdict.Fail, Ran("windows", "ours\n").Verdict);
        Assert.Equal(Verdict.Pass, Ran("windows", "bash\n").Verdict);
        Assert.Equal(Verdict.XPass, Ran("macos", "bash\n").Verdict); // now right: the mark must go
    }

    [Fact]
    public void KnownGap_FailingInAnotherWay_IsReported()
    {
        Assert.Null(SpecRunner.UnknownFailure(Ran("linux", "ours\n"), "linux"));
        Assert.Contains("[Changed]", SpecRunner.UnknownFailure(Ran("linux", "worse\n"), "linux"));
        Assert.Contains("[Changed]", SpecRunner.UnknownFailure(Ran("linux", "ours\n", status: 1), "linux"));
    }

    [Fact]
    public void KnownGap_WithoutARecordOfWhatItDoes_IsReported_WithTheLineToAdd()
    {
        var text = Text[..Text.IndexOf("## NOW", StringComparison.Ordinal)];
        var r = SpecRunner.Judge(Assert.Single(SpecParser.Parse("t", text).Cases), new ExecResult(0, "ours\n", ""));
        Assert.Contains("## NOW ps-bash@macos {\"status\":0,\"stdout\":\"ours\\n\"}", SpecRunner.UnknownFailure(r, "macos"));
    }

    [Fact]
    public void Record_DoesNotHoldTheRunsOwnPaths()
    {
        var dir = Path.Combine(Path.GetTempPath(), "case-1");
        Assert.Equal("{CASE}/a {CASE}\n", SpecRunner.Portable(new ExecResult(0, $"{dir}/a {dir}\n", "") { CaseDir = dir }));
    }

    [Fact]
    public void Format_KeepsSystemsOwnerAndRecord()
        => Assert.Equal(Text, SpecParser.Format(SpecParser.Parse("t", Text)));

    [Theory]
    [InlineData("## XFAIL ps-bash@amiga gap-x r")]
    [InlineData("## XFAIL ps-bash gap-x r\n## XFAIL ps-bash gap-y r")]
    [InlineData("## NOW ps-bash@linux {\"status\":0,\"stdout\":\"x\"}")]
    [InlineData("## XFAIL ps-bash gap-x r\n## NOW ps-bash@linux {}")]
    public void MalformedMark_IsRefused(string marks)
        => Assert.Throws<SpecFormatException>(() => SpecParser.Parse("t", $"#### c\necho hi\n## stdout: x\n{marks}\n"));
}
