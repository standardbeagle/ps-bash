using PsBash.Core.Transpiler;
using Xunit;

namespace PsBash.Core.Tests.Transpiler;

/// <summary>
/// `[ -d /tmp ]` is true in bash everywhere. On Windows /tmp is the temp directory; the emitter rewrote
/// `/tmp/x` but left a bare `/tmp` to the current drive's \tmp, which exists only where someone made it
/// (absent on a CI runner). A bare /tmp operand must go through the runtime path policy like any other.
/// </summary>
public class BareTmpFileTestTests
{
    [Theory]
    [InlineData("[ -d /tmp ] && echo yes")]
    [InlineData("[ -e /tmp ]")]
    [InlineData("if [ -d /tmp ]; then echo y; fi")]
    public void Transpile_FileTestOnBareTmp_GoesThroughTheRuntimePathPolicy(string bash)
    {
        var ps = BashTranspiler.Transpile(bash);
        Assert.Contains("MapPath", ps);
    }

    /// <summary>
    /// REGRESSION (Windows, PSBASH_UNIX_PATHS off): `[ -d /c/Windows ]` and `[[ -d /c/Windows ]]` were false while
    /// `test -d /c/Windows` was true: the emitter only maps a drive path under PSBASH_UNIX_PATHS, and the bracket forms
    /// skipped the runtime map for every literal. A literal MSYS / WSL drive path now goes through it like `test`'s.
    /// </summary>
    [Theory]
    [InlineData("[ -d /c/Windows ]")]
    [InlineData("[[ -d /c/Windows ]]")]
    [InlineData("[ -f /mnt/c/Windows/win.ini ]")]
    [InlineData("[[ -e /d ]] && echo y")]
    public void Transpile_FileTestOnAUnixDrivePath_GoesThroughTheRuntimePathPolicy(string bash)
    {
        var ps = BashTranspiler.Transpile(bash);
        Assert.Contains("MapPath", ps);
    }

    [Theory]
    [InlineData("[ -d /usr/bin ]")]
    [InlineData("[[ -f /etc/hosts ]]")]
    public void Transpile_FileTestOnAPosixPath_IsLeftAlone(string bash)
    {
        Assert.DoesNotContain("MapPath", BashTranspiler.Transpile(bash));
    }

    [Fact]
    public void Transpile_FileTestOnAnOrdinaryLiteral_IsLeftAlone()
    {
        Assert.DoesNotContain("MapPath", BashTranspiler.Transpile("[ -d somedir ]"));
    }
}
