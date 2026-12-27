using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>Scripts ps-bash refused to read although bash runs them (found by replaying recorded agent commands).</summary>
public class ReservedWordDifferentialTests
{
    [SkippableTheory]
    [InlineData("for s in todo doing done; do echo \"$s\"; done")]
    [InlineData("for s in if then else elif fi do esac while until case in function; do echo \"$s\"; done")]
    [InlineData("for s in done\ndo echo \"$s\"; done")]
    [InlineData("for s in done; do for t in do $s; do echo \"$s$t\"; done; done")]
    [InlineData("for s in a fi; do if true; then echo $s; fi; done | sort -r")]
    public Task AForList_HasNoReservedWords(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(60));

    [SkippableTheory]
    [InlineData("cd \"$(mktemp -d)\"; printf 'a(\\nb\\nc(\\n' > f; echo $(($(grep -c '(' f)-1)); echo \"n=$(( $(grep -c \"a(\" f) + 1 ))\"")]
    [InlineData("x=$(( $(printf '%s' ')))' | wc -c) + 1 )); echo $x")]
    [InlineData("echo $(( $(echo \\) | wc -l) * 2 ))")]
    public Task AQuotedParen_InsideArithmetic(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(60));

    [SkippableTheory]
    [InlineData("for x in { a } !; do echo \"<$x>\"; done")]
    [InlineData("for x in ! }; do for y in {; do echo \"$x$y\"; done; done")]
    public Task AForList_TakesBracesAndBang(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(60));
}
