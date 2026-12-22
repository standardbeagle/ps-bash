using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// R22 differential oracle for grep. Each script runs in real bash AND ps-bash
/// and the canonicalized stdout/stderr/exit are diffed against GNU grep.
///
/// Covered regressions:
///   - repeated <c>-e A -e B</c> crashed the PowerShell binder ("parameter 'E'
///     is specified more than once")
///   - the <c>-ie</c> / <c>-ve</c> / <c>-we</c> bundles: <c>-ve</c> was taken
///     as <c>-Verbose</c>, <c>-ie</c> / <c>-we</c> reported "invalid option"
///   - <c>-A</c>/<c>-B</c>/<c>-C</c> were ignored on pipeline input
/// </summary>
public class GrepDifferentialTests
{
    // 30 s: every ps-bash spawn starts a fresh host that is ~8 s cold on a
    // loaded Windows box (see XargsBasenameDifferentialTests).
    private static Task Eq(string script) =>
        AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(30));

    [SkippableFact]
    public Task Grep_RepeatedDashE_OrPatterns()
        => Eq("printf 'apple\\nbanana\\ncherry\\n' | grep -e apple -e cherry");

    [SkippableFact]
    public Task Grep_DashIeBundle_IgnoreCase()
        => Eq("printf 'Apple\\nbanana\\nAPPLE\\n' | grep -ie apple");

    [SkippableFact]
    public Task Grep_DashVeBundle_Inverts()
        => Eq("printf 'apple\\nbanana\\ncherry\\n' | grep -ve apple");

    [SkippableFact]
    public Task Grep_DashWeBundle_WordRegexp()
        => Eq("printf 'cat\\ncatastrophe\\nwildcat\\n' | grep -we cat");

    [SkippableFact]
    public Task Grep_PipelineContextA_EmitsAfter()
        => Eq("printf 'a\\nb\\nc\\n' | grep -A1 a");

    [SkippableFact]
    public Task Grep_PipelineContextB_EmitsBefore()
        => Eq("printf 'a\\nb\\nc\\n' | grep -B1 c");

    [SkippableFact]
    public Task Grep_PipelineContextC_EmitsAround()
        => Eq("printf 'a\\nb\\nc\\nd\\ne\\n' | grep -C1 c");

    // BRE escaped metachars are GNU operators: `\|` alternation, `\(…\)` group + backref,
    // `\{n\}` interval, `\+` / `\?`. They were left as .NET literals, so `grep 'a\|b'`
    // matched nothing (exit 1). Bare `| ( { + ?` stay literal.
    private const string BreInput = "printf 'foo\\nbar\\na|b\\n(foo)\\nfo{2}\\nfoofoo\\nfofo\\nx?\\n'";

    [SkippableFact]
    public Task Grep_Bre_EscapedPipe_IsAlternation()
        => Eq(BreInput + " | grep 'foo\\|bar'");

    [SkippableFact]
    public Task Grep_Bre_EscapedGroup_Backref()
        => Eq(BreInput + " | grep '\\(fo\\)\\1'");

    [SkippableFact]
    public Task Grep_Bre_EscapedInterval_PlusQuestion()
        => Eq(BreInput + " | grep -e 'o\\{2\\}' -e 'r\\+$' -e '^x\\?f'");

    [SkippableFact]
    public Task Grep_Bre_BareMetachars_AreLiteral()
        => Eq(BreInput + " | grep -e 'a|b' -e '(foo)' -e 'fo{2}' -e 'x?'");

    [SkippableFact]
    public Task Grep_Bre_GroupedAlternation_Anchored()
        => Eq(BreInput + " | grep '^\\(a\\|b\\)'");

    // `[[:punct:]]` rewrites to `\p{P}\p{S}`; the BRE pass escaped its braces → "Malformed \p{X}".
    [SkippableFact]
    public Task Grep_Bre_PunctClass_Compiles()
        => Eq("printf 'a!b\\nab\\n' | grep '[[:punct:]]'");

    // `grep -r` passes over every link it meets and enters one only when it is named; `-R` follows them and ends at a
    // loop. It used to follow all of them: a file was searched under each of its names, and `ln -s . loop` 40 levels deep.
    [SkippableFact]
    public Task Grep_Recursive_PassesOverLinks()
        => Eq("cd \"$(mktemp -d)\" || exit 1; mkdir -p t/d o; echo x > t/f; echo x > o/g; ln -s ../f t/d/lf; ln -s ../../o t/d/lo; "
            + "ln -s . t/loop; ln -s nowhere t/dang; ln -s o cl; grep -r x t; echo rc=$?; grep -rc x t; "
            + "grep -r x cl t/d/lf; echo rc=$?; grep -r x cl/; (cd t && grep -r x); grep -r x t/loop");

    [SkippableFact]
    public Task Grep_DereferenceRecursive_FollowsLinks_AndEndsAtALoop()
        => Eq("cd \"$(mktemp -d)\" || exit 1; mkdir -p t/d o; echo x > t/f; echo x > o/g; ln -s ../f t/d/lf; ln -s ../../o t/d/lo; "
            + "ln -s . t/loop; ln -s ../t o/back; grep -R x t 2>/dev/null | sort; grep -R x t 2>&1 >/dev/null | sort");

    [SkippableFact]
    public Task Grep_Recursive_PassesOverAPipe()
        => EqUnix("cd \"$(mktemp -d)\" || exit 1; mkdir t; echo x > t/f; mkfifo t/p; grep -r x t; echo rc=$?");

    private static Task EqUnix(string script)
    {
        Skip.If(OperatingSystem.IsWindows(), "no mkfifo on Windows");
        return AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(30));
    }
}
