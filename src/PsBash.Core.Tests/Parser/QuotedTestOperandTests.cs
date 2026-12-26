using PsBash.Core.Parser;
using Xunit;

namespace PsBash.Core.Tests.Parser;

/// <summary>A partly quoted word in a test or a <c>case</c> is one PowerShell string: no quote mark of the script is left in it.
/// The answers beside bash are in <c>Differential.Tests/QuotedTestOperandTests</c>.</summary>
public class QuotedTestOperandTests
{
    [Theory]
    [InlineData("[ -f a'b'c ]", "Test-BashPath 'abc'")]
    [InlineData("[[ -f a\\ c ]]", "Test-BashPath 'a c'")]
    [InlineData("[ a'b'c = abc ]", "'abc' -ceq 'abc'")]
    [InlineData("case a'b'c in abc) :;; esac", "switch ('abc')")]
    [InlineData("[ ./\"$n\" = x ]", "\"./$env:n\" -ceq 'x'")]
    public void Transpile_PartlyQuotedOperand_IsOneString(string bash, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile(bash));

    [Theory]
    [InlineData("[[ $x =~ a\\bc ]]", "('a' + [PsBash.Cmdlets.BashPatternMatch]::EreQuote('b') + 'c')")]
    [InlineData("[[ $x =~ a\\.c ]]", "('a' + [PsBash.Cmdlets.BashPatternMatch]::EreQuote('.') + 'c')")]
    [InlineData("[[ $x =~ ^\\d$ ]]", "('^' + [PsBash.Cmdlets.BashPatternMatch]::EreQuote('d') + '$')")]
    public void Transpile_RegexBackslash_QuotesALetterAndKeepsSyntax(string bash, string pattern)
        => Assert.Contains(pattern, PsEmitter.Transpile(bash));
}
