using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>Which scripts get a line's exact bytes, CR included (<see cref="SedLineEnds"/>). What sed then writes, beside
/// bash: LineEndsAreKeptTests.</summary>
public class SedLineEndsTests
{
    [Theory]
    // It names a CR.
    [InlineData(@"s/\r$//", true)]
    [InlineData("s/\r$//", true)]
    [InlineData(@"s/\x0d//", true)]
    [InlineData(@"s/\x0D$//", true)]
    [InlineData(@"s/\xd$//", true)]
    [InlineData(@"s/\o15//", true)]
    [InlineData(@"s/\o015//", true)]
    [InlineData(@"s/\d013//", true)]
    [InlineData(@"s/\d13//", true)]
    [InlineData(@"s/\cM//", true)]
    [InlineData(@"y/\r/x/", true)]
    [InlineData(@"s/x/\r/", true)]
    // It names a class that holds one.
    [InlineData("s/[[:space:]]*$//", true)]
    [InlineData("s/[[:cntrl:]]//g", true)]
    [InlineData(@"s/\s*$//", true)]
    // It does not.
    [InlineData("s/x$/y/", false)]
    [InlineData("s/$/!/", false)]
    [InlineData(@"s/C:\\repo/D:\\repo/", false)]
    [InlineData(@"s/\\r/x/", false)]
    [InlineData(@"s/\x41/b/", false)]
    [InlineData(@"s/\xd1/b/", false)]
    [InlineData(@"s/\o151/x/", false)]
    [InlineData(@"s/\d130/x/", false)]
    [InlineData(@"s/\n/x/", false)]
    [InlineData("s/[[:alpha:]]*$//", false)]
    [InlineData("s/[[:blank:]]*$//", false)]
    [InlineData("", false)]
    public void NamesACr(string script, bool expected) => Assert.Equal(expected, SedLineEnds.NamesACr(script));

    [Theory]
    [InlineData('N', true)]
    [InlineData('D', true)]
    [InlineData('P', true)]
    [InlineData('G', true)]
    [InlineData('H', true)]
    [InlineData('h', true)]
    [InlineData('g', true)]
    [InlineData('x', true)]
    [InlineData('l', true)]
    [InlineData('w', true)]
    [InlineData('W', true)]
    [InlineData('e', true)]
    [InlineData('p', false)]
    [InlineData('d', false)]
    [InlineData('n', false)]
    [InlineData('a', false)]
    [InlineData('i', false)]
    [InlineData('c', false)]
    [InlineData('y', false)]
    [InlineData('q', false)]
    [InlineData('=', false)]
    public void ACommandThatSeesOrMovesTheBytes(char command, bool expected)
        => Assert.Equal(expected, SedLineEnds.WorksOnExactBytes([], [new InvokeBashSedCommand.SedCommand { Type = command }], nullData: false));

    [Fact]
    public void NulSeparatedRecords_AreExact() => Assert.True(SedLineEnds.WorksOnExactBytes(["s/a/b/"], [], nullData: true));
}
