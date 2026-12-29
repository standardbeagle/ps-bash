using PsBash.Core.Parser;
using Xunit;

namespace PsBash.Core.Tests.Parser;

/// <summary>bash expands a command's words before it applies its redirects: the redirect stands on the call, after the
/// statement that expands the words, never on the block around both. Behavior: Differential.Tests
/// <c>CommandSubRedirectOrderDifferentialTests</c>.</summary>
public class CommandSubRedirectOrderTests
{
    [Theory]
    [InlineData("echo $(f) 2>/dev/null", "Invoke-BashEcho @__bashsplat0 2>$null }")]
    [InlineData("echo in | cat $(f) 2>/dev/null", "Invoke-BashCat @__bashsplat0 2>$null }")]
    [InlineData("eval $(f) 2>/dev/null", ") -join ' '; . { ")]
    [InlineData("set -- $(f) 2>/dev/null", "; . { $global:LASTEXITCODE = 0 } 2>$null }")]
    public void Transpile_RedirectedCommand_ExpandsItsWordsBeforeTheRedirect(string bash, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile(bash)!);

    [Fact]
    public void Transpile_WordsReadTheRedirectTarget_NothingIsCollectedFirst()
        => Assert.DoesNotContain("@(& {", PsEmitter.Transpile("echo $(cat f) x > f")!);
}
