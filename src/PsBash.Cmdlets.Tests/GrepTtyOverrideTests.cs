using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <c>PSBASH_GREP_TTY</c> is a ps-bash host setting (no GNU equivalent, so hand-written asserts): the same tri-state as
/// <c>PSBASH_RG_TTY</c> through <see cref="BashRuntime.IsTruthyConfigValue"/> — <c>1/true/yes/on</c> in any case force
/// "terminal", any other non-empty value forces "not a terminal", unset/blank falls back to <c>PSBASH_PTY_ATTACHED</c>.
/// It compared case-sensitively, so <c>PSBASH_GREP_TTY=TRUE</c> meant "not a terminal".
/// </summary>
public class GrepTtyOverrideTests
{
    private static Func<string, string?> Env(string? grepTty, string? pty = null, string? term = "xterm") => name => name switch
    {
        "PSBASH_GREP_TTY" => grepTty,
        "PSBASH_PTY_ATTACHED" => pty,
        "TERM" => term,
        _ => null,
    };

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData("Yes")]
    [InlineData(" ON ")]
    public void TruthyAnyCase_ForcesTerminal(string value)
        => Assert.True(GrepStyle.StdoutIsTerminal(Env(value)));

    [Theory]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("OFF")]
    [InlineData("nope")]
    public void OtherNonEmpty_ForcesNotTerminal_EvenUnderAPty(string value)
        => Assert.False(GrepStyle.StdoutIsTerminal(Env(value, pty: "1")));

    [Theory]
    [InlineData(null, "TRUE", true)]
    [InlineData("", "1", true)]
    [InlineData("  ", null, false)]
    public void Unset_FallsBackToThePtyHandOff(string? value, string? pty, bool expected)
        => Assert.Equal(expected, GrepStyle.StdoutIsTerminal(Env(value, pty)));

    [Fact]
    public void DumbOrMissingTerm_IsNeverATerminal()
    {
        Assert.False(GrepStyle.StdoutIsTerminal(Env("1", term: "dumb")));
        Assert.False(GrepStyle.StdoutIsTerminal(Env("1", term: null)));
    }
}
