using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A <c>while read</c> loop at a last line without a newline: <c>read</c> fails on it, so the body does not run, but the
/// variables hold its fields after the loop. REGRESSION, all silent: a loop over a literal file name (and a piped loop) ran
/// the body for that line, and every form left the variables empty.
/// </summary>
public class ReadLoopUnterminatedLineDifferentialTests
{
    private static Task Eq(string script) =>
        AssertOracle.EqualAsync("cd \"$(mktemp -d)\"; f=p; " + script, timeout: TimeSpan.FromSeconds(60));

    // The name written out (the loop iterates the file's records) and known only at run time (it reads a shared stdin).
    [SkippableTheory]
    [InlineData(@"printf '1\n2' > p; while read l; do echo ""[$l]""; done < p; echo ""l=$l""")]
    [InlineData(@"printf '1\n2' > p; while read l; do echo ""[$l]""; done < ""$f""; echo ""l=$l""")]
    [InlineData(@"printf '1\n2\n' > p; while read l; do echo ""[$l]""; done < p; echo ""l=$l""")]
    [InlineData(@"printf '1\n2\n' > p; while read l; do echo ""[$l]""; done < ""$f""; echo ""l=$l""")]
    [InlineData(@"printf 'only' > p; while read -r l; do echo ""[$l]""; done < p; echo ""l=$l $?""")]
    [InlineData(@"printf '' > p; l=old; while read -r l; do echo ""[$l]""; done < p; echo ""l=$l""")]
    public Task TheBodyDoesNotRun_AndTheVariableHoldsTheLine(string script) => Eq(script);

    [SkippableTheory]
    [InlineData(@"printf '1\n2' > p; while read l || [ -n ""$l"" ]; do echo ""[$l]""; done < p; echo ""l=$l""")]
    [InlineData(@"printf '1\n2' > p; while read l || [ -n ""$l"" ]; do echo ""[$l]""; done < ""$f""; echo ""l=$l""")]
    [InlineData(@"printf '1\n2\n' > p; while IFS= read -r l || [[ -n $l ]]; do echo ""[$l]""; done < p; echo ""l=$l""")]
    [InlineData(@"printf '1\n2' | while read l || [ -n ""$l"" ]; do echo ""[$l]""; done")]
    public Task TheOrNotEmptyIdiom_RunsTheBodyForIt(string script) => Eq(script);

    [SkippableTheory]
    [InlineData(@"printf 'x\n a  b c ' > p; for g in p; do while read -r a b; do echo ""[$a][$b]""; done < ""$g""; echo ""[$a][$b]""; done; while read -r a b; do :; done < p; echo ""[$a][$b]""")]
    [InlineData(@"printf 'x\n  a:b ' > p; while IFS= read -r l; do :; done < p; echo ""[$l]""; while IFS=: read -r a b; do :; done < p; echo ""[$a][$b]""")]
    [InlineData(@"printf 'x\na\\ b\\' > p; while read a b; do :; done < p; echo ""[$a][$b]""; while read a b; do :; done < ""$f""; echo ""[$a][$b]""")]
    [InlineData(@"printf 'x\na\\\nb' > p; while read l; do echo ""<$l>""; done < p; echo ""[$l]""; while read l; do echo ""<$l>""; done < ""$f""; echo ""[$l]""")]
    [InlineData(@"printf 'x\na\\\n' > p; while read l; do echo ""<$l>""; done < p; echo ""[$l]""; while read l; do echo ""<$l>""; done < ""$f""; echo ""[$l]""")]
    public Task TheLastLine_IsCutLikeAnyOther(string script) => Eq(script);

    [SkippableTheory]
    [InlineData(@"printf '1\n2\n3' > p; while read a; do read b; echo ""$a-$b""; done < p; echo ""[$a][$b]""")]
    [InlineData(@"printf '1\n2\n3\n4' > p; while read a; do read b; echo ""$a-$b""; done < p; echo ""[$a][$b]""")]
    [InlineData(@"printf '1\n2' > p; while read a; do echo ""$a""; break; done < p; echo ""[$a]""")]
    [InlineData(@"printf '1\n2' > p; r() { local l; while read -r l; do echo ""<$l>""; done < p; echo ""[$l]""; }; l=out; r; echo ""$l""")]
    [InlineData(@"printf '1\n2' > p; while read a; do while read b; do echo ""$a$b""; done < ""$f""; echo ""b=$b""; done < ""$f""; echo ""a=$a""")]
    public Task OtherReadersAndLoops_LeaveTheLineAlone(string script) => Eq(script);

    [SkippableTheory]
    [InlineData(@"printf '1\n2' | while read l; do echo ""[$l]""; done; echo ""s=$?""")]
    [InlineData(@"printf '1\n2' | { while read -r l; do echo ""[$l]""; done; echo ""l=$l""; }")]
    [InlineData(@"{ printf a; echo b; printf c; } | while read -r l; do echo ""[$l]""; done")]
    [InlineData(@"{ printf 'a\nb'; printf ''; printf 'c\nd\n'; } | while read l; do echo ""[$l]""; done")]
    [InlineData(@"while read -r l; do echo ""[$l]""; done < <(printf '1\n2'); echo ""l=$l""")]
    [InlineData(@"while read -r l; do echo ""[$l]""; done <<< $'1\n2'; echo ""l=$l""")]
    public Task APipe_AProcessSubstitution_AndAHereString(string script) => Eq(script);
}
