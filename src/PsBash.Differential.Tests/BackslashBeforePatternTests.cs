using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A literal backslash before a pattern begins a file name, as in bash, on every path that expands words. On Windows
/// <c>\\*</c> listed the root of the current drive, and <c>$dir\\*</c> did with an empty dir. The words are only printed, in an
/// empty private directory. That the other commands get the same words is <c>Core.Tests/Parser/BackslashBeforePatternTests</c>;
/// the words themselves, alone and glued, are in <see cref="WordShapeTests"/>.
/// <para>
/// Windows spellings bash cannot judge (<c>C:\\dir\\*</c>, <c>dir\\*</c>) are in <c>Cmdlets.Tests/BashGlobTests</c>: a backslash
/// separates only after a name or a drive letter, so an expansion never starts higher than the script wrote.
/// </para>
/// </summary>
public class BackslashBeforePatternTests
{
    private static Task Eq(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(30));

    [SkippableFact]
    public Task Lists_ArraysAndPositionals()
        => Eq("cd \"$(mktemp -d)\" || exit 1; e=; for w in \\\\*; do printf '<%s>\\n' \"$w\"; done; for w in $e\\\\* \"$e\"\\\\*/x '\\'* \\\\\\\\*; do printf '<%s>\\n' \"$w\"; done; "
            + "a=(\\\\* $e\\\\*); a+=(\"$e\"\\\\*); a[3]=$e\\\\*; printf '<%s>\\n' ${#a[@]} \"${a[@]}\"; set -- $e\\\\* \\\\\\\\srv\\\\share\\\\*; printf '<%s>\\n' $# \"$@\"");

    [SkippableFact]
    public Task CommandsThatRunCommands()
        => Eq("cd \"$(mktemp -d)\" || exit 1; e=; echo q | xargs -I{} printf '<%s>\\n' $e\\\\* {}\\\\*; printf '%s\\n' \"'\\\\\\\\*'\" | xargs printf '<%s>\\n'; "
            + "find . -maxdepth 0 -exec printf '<%s>\\n' $e\\\\* {}\\\\* \\;; eval 'printf \"<%s>\\n\" \\\\* $e\\\\*'; f() { printf '<%s>\\n' $# \"$@\"; }; f $e\\\\* \\\\*; printf '<%s>\\n' $(printf '<%s>\\n' $e\\\\*)");

    [SkippableFact]
    public Task ValuesOfVariables()
        => Eq("cd \"$(mktemp -d)\" || exit 1; v='\\\\*'; w='\\*'; u='\\\\srv\\share\\*'; printf '<%s>\\n' $v $w $u x$v \"$v\"* $(echo '\\\\*')");

    [SkippableFact]
    public Task RedirectTarget_IsOneName()
        => Eq("cd \"$(mktemp -d)\" || exit 1; e=; { : < $e\\\\*; } 2>&1 | grep -c ambiguous; { : < \\\\*; } 2>/dev/null; echo $?");

    [SkippableFact]
    public Task NullglobAndFailglob_SeeNoMatch()
        => Eq("cd \"$(mktemp -d)\" || exit 1; e=; shopt -s nullglob; set -- $e\\\\* \\\\*; echo $#; shopt -u nullglob; shopt -s failglob\n{ echo $e\\\\*; } 2>/dev/null\necho $?");
}
