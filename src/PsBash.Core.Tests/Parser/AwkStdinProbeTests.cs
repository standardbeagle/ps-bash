using PsBash.Core.Parser;
using PsBash.Core.Transpiler;
using Xunit;

namespace PsBash.Core.Tests.Parser;

/// <summary>
/// GNU awk reads no input when its program has nothing but BEGIN rules (and function definitions): no main rule, no END,
/// no getline. REGRESSION: the stdin decisions counted the program as awk's pattern and fed it the scope's stdin, so
/// <c>sleep 30 | ps-bash -c 'awk "BEGIN{print 42}"; echo after'</c> forwarded the launcher's stdin and waited for its
/// end (oracle, bash 5.2.21 + gawk 5.2.1: <c>printf 'a\nb\n' | { awk 'BEGIN{print 42}'; cat; }</c> prints 42, a, b).
/// </summary>
public class AwkStdinProbeTests
{
    [Theory]
    [InlineData("BEGIN{print 42}")]
    [InlineData("BEGIN { print 42 }")]
    [InlineData("  BEGIN {x=1}\nBEGIN { print x }  ")]
    [InlineData("BEGIN { print \"}\" }")]
    [InlineData("BEGIN { print \"a\\\"}\" }")]
    [InlineData("BEGIN { if (\"a\" ~ /}/) print 1 }")]
    [InlineData("BEGIN { print 4/2; print 6/3 }")]
    [InlineData("BEGIN { a[1]=1; for (k in a) print k } # a comment with { and }")]
    [InlineData("function f(x) { return x*2 }\nBEGIN { print f(21) }")]
    [InlineData("func f(x)\n{ return x }; BEGIN { print f(1) }")]
    [InlineData("BEGIN { print \"x\" > \"/dev/stderr\"; exit 3 }")]
    [InlineData("BEGIN { while (i < 3) { i++; if (i == 2) { continue } print i } }")]
    public void ShouldFeed_BeginOnlyProgram_IsNotFed(string program)
    {
        Assert.False(StdinReaders.ShouldFeed("awk", new[] { program }));
        Assert.False(StdinReaders.ShouldFeed("awk", new[] { "-v", "x=1", program }));
        Assert.False(StdinReaders.ShouldFeed("awk", new[] { "-F:", program }));
        // gawk: even a `-` operand is not read when there is nothing to read it for.
        Assert.False(StdinReaders.ShouldFeed("awk", new[] { program, "-" }));
        Assert.False(StdinReaders.MayReadStdin("awk", new[] { program }));
    }

    [Theory]
    [InlineData("{print}")]
    [InlineData("BEGIN{x=1} {print}")]
    [InlineData("BEGIN{print 1} END{print NR}")]
    [InlineData("END{print NR}")]
    [InlineData("BEGIN { print \"}\" } { print }")]
    [InlineData("BEGIN { print 4/2 } /x/ { print }")]
    [InlineData("BEGIN { getline; print }")]
    [InlineData("BEGIN { while ((getline line) > 0) n++; print n }")]
    [InlineData("BEGIN { \"date\" | getline d; print d }")]
    [InlineData("BEGINFILE { print FILENAME }")]
    [InlineData("BEGIN { print 1 }\nNR==1")]
    [InlineData("BEGIN { print \"unterminated }")]
    [InlineData("BEGIN { print 1 ")]
    [InlineData("@include \"x.awk\"\nBEGIN { print 1 }")]
    [InlineData("")]
    public void ShouldFeed_ProgramThatMayReadInput_IsFed(string program)
    {
        Assert.True(StdinReaders.ShouldFeed("awk", new[] { program }));
        Assert.True(StdinReaders.MayReadStdin("awk", new[] { program }));
    }

    [Fact]
    public void ShouldFeed_ProgramFromFileOrNonLiteral_StaysConservative()
    {
        Assert.True(StdinReaders.ShouldFeed("awk", new[] { "-f", "prog.awk" }));
        Assert.True(StdinReaders.ShouldFeed("awk", new string?[] { null }));
    }

    [Theory]
    [InlineData("awk 'BEGIN{print 42}'; echo after")]
    [InlineData("awk -v n=3 'BEGIN { for (i = 1; i <= n; i++) print i }'")]
    [InlineData("x=$(awk 'BEGIN{print 42}'); echo $x")]
    public void Transpile_BeginOnlyAwk_DoesNotForwardTheLauncherStdin(string bash)
    {
        Assert.Null(BashTranspiler.TranspileWithLauncherStdin(bash));
    }

    [Fact]
    public void Transpile_AwkWithAMainRule_ForwardsTheLauncherStdin()
    {
        Assert.NotNull(BashTranspiler.TranspileWithLauncherStdin("awk '{print $1}'"));
    }
}
