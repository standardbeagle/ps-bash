using PsBash.Core.Parser;
using Xunit;

namespace PsBash.Core.Tests.Parser;

/// <summary>
/// PowerShell expands <c>*</c> and a leading <c>~</c> in arguments to a program that are not written in quotes. What each
/// form does against bash is in Differential.Tests/ProgramArgumentsTests; here is which commands take the detour.
/// </summary>
public class ProgramArgumentsTests
{
    [Theory]
    [InlineData("prog \"$@\"", "& (Resolve-BashProgram prog $__bashsplat0) @__bashsplat0")]
    [InlineData("prog -a $v \"${a[@]}\"", "& (Resolve-BashProgram prog $__bashsplat0 $__bashsplat1) -a @__bashsplat0 @__bashsplat1")]
    [InlineData("/usr/bin/prog *", "& (Resolve-BashProgram /usr/bin/prog $__bashsplat0) @__bashsplat0")]
    [InlineData("command -v prog || prog() { :; }; prog \"$@\"", "& (Resolve-BashProgram prog $__bashsplat0) @__bashsplat0")]
    [InlineData("man \"$@\"", "& (Resolve-BashProgram man $__bashsplat0) @__bashsplat0")]
    [InlineData("prog --% \"$v\"", "Invoke-BashNative -- prog '--%' ")]
    [InlineData("$cmd $v", "& (Resolve-BashProgram $__bashhead $__bashsplat0) @__bashsplat0")]
    [InlineData("\"$@\"", "& (Resolve-BashProgram (Resolve-BashCommand $__dyn[0]")]
    [InlineData("prog $((0))\"$s\"", "& (Resolve-BashProgram prog $__bashsplat0) @__bashsplat0")]
    public void SplattedOperandsOfAProgram_ChooseItsLauncherAtRunTime(string bash, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile(bash));

    /// <summary>A substitution may make a file that another argument matches, so it runs before the launcher is chosen.</summary>
    [Fact]
    public void ASubstitutionBesideASplat_RunsBeforeTheLauncherIsChosen()
    {
        var ps = PsEmitter.Transpile("prog \"$@\" \"$(cmd)\"")!;
        Assert.InRange(ps.IndexOf("cmd ", StringComparison.Ordinal), 0, ps.IndexOf("Resolve-BashProgram", StringComparison.Ordinal));
        Assert.EndsWith("@__bashsplat0 \"$__bashsplat1\" }", ps);
    }

    // `prog ~"$e"`: one value, so quotes are enough.
    [Theory]
    [InlineData("prog ~\"$e\"")]
    [InlineData("prog <(:)'*'")]
    [InlineData("prog ~-")]
    public void OneWordOperandThatMayHoldAPattern_IsInQuotes(string bash)
        => Assert.Matches("(^|[ {])prog \"[^ ]", PsEmitter.Transpile(bash)!);

    // ps-bash's own commands and PowerShell commands bind what they are given.
    [Theory]
    [InlineData("rm \"$@\"")]
    [InlineData("echo $v")]
    [InlineData("Get-Thing $v")]
    [InlineData("./x.sh \"$@\"")]
    [InlineData("prog a \"$x\" 'b*' -c \"$((1+2))\" \"$?\"")]
    public void OtherCommands_AreCalledAsBefore(string bash)
    {
        var ps = PsEmitter.Transpile(bash)!;
        Assert.DoesNotContain("Resolve-BashProgram", ps);
        Assert.DoesNotContain("$args[0] }", ps);
    }
}
