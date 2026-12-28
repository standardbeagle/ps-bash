using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// sed's two-address ranges, <c>c</c> over them and the order of a cycle's output, against GNU sed 4.9 (<c>SedRange</c>).
/// REGRESSION: <c>+N</c> and <c>~N</c> ends were refused, and, silently: a range was worked out from the raw input lines, so an
/// earlier <c>s</c> or <c>d</c>, or a block that skipped the command, did not change where it began; <c>2,p</c> ran to the end;
/// <c>5,2p</c> printed nothing; <c>2,3!c</c> printed its text once; <c>i</c> came before an earlier <c>p</c>.
/// </summary>
public class SedRangeDifferentialTests
{
    private static Task Eq(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(60));

    /// <summary>Several scripts over the same twenty lines, each result on one line of the output.</summary>
    private static Task EachOverTwentyLines(string options, params string[] scripts) =>
        Eq(string.Join("\n", scripts.Select(s => $"seq 20 | sed {options} '{s}' | tr '\\n' ' '; echo")));

    [SkippableFact]
    public Task RelativeEnds() => EachOverTwentyLines("-n",
        "3,+2p", "/3/,+1p", "4,+0p", "/3/,+p", "3,~4p", "4,~4p", "/^8$/,~4p", "5,~0p", "1~4,~4p", "2~4,+1p", "/2/ , + 1p", "3,+2!p");

    [SkippableFact]
    public Task EndBeforeStart_SelectsOneLine() => EachOverTwentyLines("-n",
        "5,2p", "/1/,3p", "$,3p", "2,0p", "/2/,0p", "5,${2,3p}", "5,${2,5p}", "/^[4-6]$/{3,2p}");

    [SkippableFact]
    public Task TheStartIsAnyAddress() => EachOverTwentyLines("-n",
        "0~4,/1/p", "$,/x/p", "1~3,+1p", "2,/2/p", "0,/1/p", "2,4~2p", "1~2 ,3p", "1 ~ 2p");

    [SkippableFact]
    public Task ARangeMovesOnlyWhenItsCommandIsReached() => EachOverTwentyLines("",
        "s/3/z/;/3/,/6/s/$/x/", "s/3/z/;/z/,/6/s/$/x/", "3d;/3/,/6/s/$/x/", "2,4{3d};/3/,/6/s/$/x/", "5,${/2/,/7/d}", "/3/,/5/{/4/!d}");

    [SkippableFact]
    public Task ARangeOverJoinedLines() => EachOverTwentyLines("-n",
        "N;/3/,/5/p", "N;/3/,+1p", "N;4,+1p", "N;3,5p", "N;/3/,5p", "N;N;/[36]/,7p", "n;/3/,/8/p", "/3/{N;N};/3/,/5/p");

    [SkippableFact]
    public Task ChangeOverARange_PrintsWhereItEnds() => Eq(string.Join("\n", new[]
    {
        "2,3", "2,3!", "3,$", "5,$", "3,9", "3,+9", "/2/,+1", "3,~4", "3,1", "/3/,/x/", "$",
    }.Select(a => $"seq 5 | sed '{a}c\\\nZ' | tr '\\n' ' '; echo")));

    [SkippableFact]
    public Task OutputAppearsWhenItsCommandRuns() => Eq(
        "seq 2 | sed -e p -e 'i\\X'; seq 2 | sed -e 'a\\A' -e p -e = ; seq 4 | sed -e '=;P;N;p' -e 'i\\X' -e 'P;D'; seq 1 | sed -e 'a\\A' -e 'c\\C'");

    [SkippableTheory]
    [InlineData("2,p")]
    [InlineData("/a/,p")]
    [InlineData("2,-3p")]
    [InlineData("+3p")]
    [InlineData("0p")]
    [InlineData("0,3p")]
    [InlineData("0,+3p")]
    [InlineData("0~0p")]
    [InlineData("2,3!!p")]
    [InlineData("1,3,5p")]
    [InlineData("2,/a")]
    [InlineData("2,")]
    public Task ABadAddress_IsRefused(string script) => Eq($"seq 5 | sed -n '{script}'; echo $?");

    [SkippableFact]
    public Task Debug_ListsTheAddresses() => Eq("seq 1 | sed --debug -n '/3/,+2p;2,+1p;/3/,~4p;1~2,3p' | head -5");

    /// <summary>N, D and q as GNU runs them: a line read inside the script writes the queued text, D always starts again, and nothing runs after the end.</summary>
    [SkippableTheory]
    [InlineData("printf 'a\\n\\n\\nb\\n' | sed '$!N; /^\\(.*\\)\\n\\1$/!P; D'")]
    [InlineData("printf 'a\\n\\n\\n\\nb\\n' | sed '/^$/N;/\\n$/D'")]
    [InlineData("printf 'a\\nb\\n' | sed -e '1a X' -e N")]
    [InlineData("printf 'a\\nb\\nc\\n' | sed -e '1a X' -e '$!N;P;D'")]
    [InlineData("printf '1\\n2\\n3\\n' | sed -e 'a X' -e N")]
    [InlineData("echo a | sed 'N;Q'; echo a | sed 'N;q5'; echo $?")]
    [InlineData("echo a | sed 'n;q5'; echo $?; echo a | sed 'q3;q5'; echo $?")]
    [InlineData("printf 'a\\nb\\n' | sed 's/a/x/;N;t e;s/$/NO/;:e'")]
    [InlineData("printf 'a\\nb\\nc\\n' | sed ':a;N;$!ba;s/\\n/,/g'")]
    [InlineData("printf 'a\\nb\\nc\\n' | sed -n '$!{N;D};p'")]
    [InlineData("printf 'a\\nb\\n' | sed '$!N;s/a/x/;t e;D;:e'")]
    public Task ReadingTheNextLine_InsideAScript(string command) => Eq(command);

    /// <summary><c>first~step</c> as the end of a range is tested on the start line too, unlike a regex.</summary>
    [SkippableTheory]
    [InlineData("seq 6 | sed -n '4,0~4p'")]
    [InlineData("seq 6 | sed -n '/4/,0~4p'")]
    [InlineData("seq 6 | sed -n '2,1~2p'")]
    [InlineData("seq 6 | sed -n '/[24]/,0~2p'")]
    [InlineData("seq 6 | sed -n '3,1~2p'")]
    [InlineData("seq 6 | sed -n '5,2~0p;2,4~0p;/2/,0~0p;2~0,4p;3~0p'")]
    public Task AStepAddress_EndsARangeOnItsStartLine(string command) => Eq(command);

    /// <summary><c>-s</c> and <c>-i</c> start each file with an empty hold space.</summary>
    [SkippableTheory]
    [InlineData("sed -s 'G;h' f1 f2")]
    [InlineData("sed -i 'G;h' f1 f2; cat f1 f2")]
    [InlineData("sed 'G;h' f1 f2")]
    [InlineData("sed -s -n 'H;${x;s/\\n/,/g;p}' f1 f2")]
    public Task FilesOnTheirOwn_ShareNoHoldSpace(string command) => Eq("cd \"$(mktemp -d)\"; echo 1 > f1; echo 2 > f2; " + command);

    /// <summary><c>//</c> with no earlier regex is an error where it is tested; the command it guards does not run.</summary>
    [SkippableTheory]
    [InlineData("printf '1\\n2\\n3\\n' | sed -n '2,//p'")]
    [InlineData("printf '1\\n' | sed -n '//!p'")]
    [InlineData("printf 'a\\n' | sed -e 'a X' -e '//p'; echo $?")]
    public Task AnAddressThatFails_RunsNoCommand(string command) => Eq(command);
}
