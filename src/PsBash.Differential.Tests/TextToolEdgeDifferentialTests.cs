using PsBash.Differential.Tests.Oracle;
using PsBash.Testing;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// Silent wrong output found by replaying recorded agent commands: an empty pipe into <c>rg</c> searched the folder and
/// into <c>paste -s</c> wrote nothing; <c>fold</c> counted characters; <c>grep -c x DIR</c> left out its count;
/// <c>ls</c> did not follow the locale's order.
/// </summary>
public class TextToolEdgeDifferentialTests
{
    private static Task Eq(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(60));

    // The oracle may have no rg, so this one states what ripgrep 14 does.
    [SkippableFact]
    public async Task Rg_AnEmptyPipe_IsAnEmptyInput()
    {
        var runner = PsBashRunner.Create().WithTimeout(60);
        Skip.If(runner.TryResolveBinary() is null, "ps-bash binary not found -- build PsBash.Shell first");
        var ps = await runner.RunScriptAsync("d=$(mktemp -d); cd \"$d\"; echo needle > f.txt; true | rg needle; echo \"rc=$?\"; cd /; rm -r \"$d\"");
        Assert.Equal("rc=1\n", ps.Stdout.Replace("\r\n", "\n"));
    }

    [SkippableTheory]
    [InlineData("true | paste -sd' '")]
    [InlineData("true | paste -sd, -")]
    [InlineData("true | paste -s - -")]
    [InlineData("true | paste")]
    [InlineData("x=$(true | paste -sd+); echo \"[$x]\"")]
    public Task Paste_AnEmptyPipe(string script) => Eq(script);

    [SkippableTheory]
    [InlineData(@"printf 'a\tbcdefghijk\n' | fold -w 9")]
    [InlineData(@"printf 'a\tb\n' | fold -w 4")]
    [InlineData(@"printf 'a\tbcd\n' | fold -b -w 3")]
    [InlineData(@"printf 'aa bb cc\n' | fold -s -w 4")]
    [InlineData(@"printf 'aa\tbb cc\n' | fold -s -w 9")]
    [InlineData(@"printf 'é é—x\n' | fold -w 3")]
    [InlineData(@"printf 'é\n' | fold -w 1 | od -An -tx1")]
    [InlineData(@"printf 'abc\b\bdef\n' | fold -w 4 | od -An -c")]
    [InlineData(@"printf 'abcdefgh ij' | fold -s -w 4")]
    [InlineData(@"printf '\n\nab\n   abc\n' | fold -s -w 4")]
    [InlineData(@"cd ""$(mktemp -d)""; printf 'aaaa bbbb\n' > f; fold -s -w 5 f")]
    public Task Fold_CountsBytesAndColumns(string script) => Eq(script);

    [SkippableTheory]
    [InlineData("grep -c x d")]
    [InlineData("grep -L x d")]
    [InlineData("grep -l x d")]
    [InlineData("grep -c x d f")]
    [InlineData("grep -s -c x d f")]
    public Task Grep_AFolder_IsReadAsEmpty(string command) => Eq("cd \"$(mktemp -d)\"; mkdir d; echo x > f; " + command + "; echo $?");

    // `... | xargs grep x 2>/dev/null` printed grep's errors: a nested command's error stream is not its wrapper's.
    [SkippableTheory]
    [InlineData("printf 'n1\\nn2\\n' | xargs grep -l x 2>/dev/null; echo $?")]
    [InlineData("printf 'n1\\nn2\\n' | xargs cat 2>&1 | sed 's/^/E:/'")]
    [InlineData("printf 'n1\\n' | xargs cat 2> err; echo $?; cat err")]
    [InlineData("printf 'n1\\n' | xargs -I{} cat {} 2>/dev/null; echo $?")]
    [InlineData("{ printf 'n1\\n' | xargs cat; } 2>/dev/null; echo $?")]
    [InlineData("x=$(printf 'f\\nn1\\n' | xargs -n1 cat 2>/dev/null); echo \"[$x]\"")]
    [InlineData("find f -exec cat nofile {} \\; 2>/dev/null; echo $?")]
    [InlineData("find f -exec cat nofile {} + 2> err; echo $?; cat err")]
    [InlineData("find f -exec sh -c 'echo out; echo err >&2' \\; 2>/dev/null")]
    [InlineData("printf 'f\\n' | xargs sh -c 'echo out; echo err >&2' 2>/dev/null")]
    public Task AChildsErrors_FollowTheRedirectOfItsWrapper(string command) =>
        Eq("cd \"$(mktemp -d)\"; echo x > f; " + command);

    // head, tail, sort and uniq took the producer's lines for file names when `<( )` was their only file.
    [SkippableTheory]
    [InlineData("tail -c 5 <(printf abcdefg)")]
    [InlineData("tail -n 3 <(true); echo $?")]
    [InlineData("head -c 5 <(true); echo $?")]
    [InlineData("head -n 1 <(printf 'f\\ng\\n')")]
    [InlineData("sort <(printf 'f\\nb\\n')")]
    [InlineData("sort -u <(cat f f) | uniq -c")]
    [InlineData("uniq <(printf 'a\\na\\nb')")]
    public Task AProcessSubstitution_IsAFileOperand(string command) =>
        Eq("cd \"$(mktemp -d)\"; echo x > f; " + command);

    [SkippableTheory]
    [InlineData("printf 'a\\nb\\n' | sed 's/a/x/g;zz'; echo $?")]
    [InlineData("printf 'a\\nb\\n' | sed 'pp'; echo $?")]
    [InlineData("printf 'a\\nb\\n' | sed -n '1{p # c\n}'; echo $?")]
    [InlineData("printf 'a\\nb\\n' | sed -n '1 p ; 2 {p}'; echo $?")]
    public Task Sed_ACommandEndsAtItsLetter(string command) => Eq(command);

    [SkippableFact]
    public Task Find_PrintsEveryDigitOfATime() =>
        Eq("cd \"$(mktemp -d)\"; echo x > f; [ \"$(stat -c %.9Y f)0\" = \"$(find f -printf %T@)\" ] && echo same");

    [SkippableTheory]
    [InlineData("C")]
    [InlineData("C.UTF-8")]
    public Task Ls_FollowsTheLocale(string locale) =>
        Eq("cd \"$(mktemp -d)\"; touch b A c.x B2 _d a1 Z.a; mkdir q; touch q/r q/S; export LC_ALL=" + locale
            + "; ls; ls -r; ls -X; ls b A c.x B2; ls -d q A; ls q");
}
