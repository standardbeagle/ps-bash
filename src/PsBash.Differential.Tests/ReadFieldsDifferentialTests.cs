using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// How <c>read</c> cuts a line into variables, in the builtin and in a <c>while read</c> loop (<c>ReadFields</c>).
/// REGRESSION, all silent: a loop kept the backslashes and the line continuations of a <c>read</c> without <c>-r</c>, split on
/// blanks when its <c>IFS=</c> prefix was quoted or expanded, and never looked at the shell's own <c>$IFS</c>; the builtin
/// kept the backslashes with two or more variables and with <c>-a</c>; both kept a separator that ends the last field.
/// </summary>
public class ReadFieldsDifferentialTests
{
    private static Task Eq(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(60));

    [SkippableTheory]
    [InlineData(@"while read x; do echo ""[$x]""; done < in.txt")]
    [InlineData(@"cat in.txt | while read x y; do echo ""[$x][$y]""; done")]
    [InlineData(@"while read x; do echo ""[$x]""; read y; echo ""<$y>""; done < in.txt")]
    [InlineData(@"read x y < in.txt; echo ""[$x][$y]""")]
    [InlineData(@"while read -r x; do echo ""[$x]""; done < in.txt")]
    [InlineData(@"while IFS= read x; do echo ""[$x]""; done < in.txt")]
    public Task Backslash_QuotesTheNextCharacter_AndJoinsLines(string command) =>
        Eq(@"cd ""$(mktemp -d)""; printf '%s\n' 'a\tb c\ d' '  one\' 'two \\ x\  ' 'C:\dir\f' 'last\' > in.txt; " + command);

    [SkippableTheory]
    [InlineData(@"while IFS='|' read -r a b c; do echo ""[$a][$b][$c]""; done <<< '1||3|4|'")]
    [InlineData(@"while IFS=""|"" read -r a b c; do echo ""[$a][$b][$c]""; done <<< '1|2|3|'")]
    [InlineData(@"sep=:; while IFS=$sep read -r a b; do echo ""[$a][$b]""; done <<< 'x:y'")]
    [InlineData(@"while IFS=$'\t' read -r a b c; do echo ""[$a][$b][$c]""; done <<< $'1\t\t3 '")]
    [InlineData(@"IFS=:; while read -r a b; do echo ""[$a][$b]""; done <<< ' x:y '")]
    [InlineData(@"f() { local IFS=,; while read -r a b; do echo ""[$a][$b]""; done <<< 'x,y,z'; }; f; read a b <<< 'x,y z'; echo ""[$a][$b]""")]
    [InlineData(@"IFS=$'\n'; while read -r a b; do echo ""[$a][$b]""; done <<< 'p q'")]
    public Task LoopSeparators_AreTheOnesReadHas(string script) => Eq(script);

    // `local IFS=,` was a PowerShell variable no splitter read, and `local IFS; IFS=,` changed the caller's.
    [SkippableTheory]
    [InlineData(@"f() { local IFS=,; v=a,b; for x in $v; do echo ""$x""; done; read p q <<< 1,2; echo ""$p""; a=(1 2); echo ""${a[*]}""; g; }; g() { v=c,d; printf '<%s>' $v ""$IFS""; }; f; echo ""$IFS"" | od -An -c")]
    [InlineData(@"f() { local IFS; IFS=,; v=a,b; printf '<%s>' $v; }; f; v='a b'; printf '<%s>' $v")]
    [InlineData(@"f() { local IFS=$'\n'; for l in $(printf 'a b\nc d\n'); do echo ""$l""; done; }; f; for l in $(printf 'a b'); do echo ""$l""; done")]
    [InlineData(@"f() { local IFS=; v='a b'; set -- $v x; echo ""$#$*""; }; f; v='a b'; set -- $v; echo ""$#$*""")]
    [InlineData(@"IFS=:; f() { local IFS=,; echo ""$*""; }; f a b; set -- a b; echo ""$*""; unset IFS; f a b; echo ""$*""")]
    [InlineData(@"IFS=:; f() { local IFS; v='a:b c'; printf '<%s>' $v; }; f; printf '<%s>' $v")]
    [InlineData(@"f() { local x=1 IFS=/ y; read -r a b <<< 'p/q'; echo ""$a $b""; }; f; read -r a b <<< 'p/q r'; echo ""$a $b""")]
    [InlineData(@"f() { local IFS=+; echo $(printf '%s' ""$*""); return 3; }; f 1 2; echo $?; (f 1 2; echo ""$*""); echo ""[$IFS]"" | wc -c")]
    public Task ALocalIfs_SplitsAndJoins_AndEndsWithItsFunction(string script) => Eq(script);

    [SkippableTheory]
    [InlineData("a:")]
    [InlineData("a:b:")]
    [InlineData("a:b::")]
    [InlineData(":a::b:c:")]
    [InlineData(" a : b  c :")]
    [InlineData("::")]
    [InlineData("")]
    public Task TheLastVariable_TakesTheRest(string line) =>
        Eq($"for i in ':' ' :' ' '; do IFS=$i read -r x <<< '{line}'; IFS=$i read -r a b <<< '{line}'; IFS=$i read -ra r <<< '{line}'; "
            + "echo \"[$x] [$a][$b] ${#r[@]}\"; printf '<%s>' \"${r[@]}\"; echo; done");

    [SkippableFact]
    public Task ArrayWords_KeepAQuotedBlank() => Eq(@"read -a r <<< 'a\ b c\\d'; echo ""${#r[@]} ${r[0]} ${r[1]}""");

    /// <summary>bash's <c>read</c> skips NUL bytes; a loop's line ended at the first one.</summary>
    [SkippableTheory]
    [InlineData("printf 'a\\0b c\\n' | while read -r x; do echo \"$x\"; done")]
    [InlineData("printf 'a\\0b c\\n' | while read x y; do echo \"$x,$y\"; done")]
    [InlineData("cd \"$(mktemp -d)\"; printf 'a\\0b\\nc\\n' > f; while IFS= read -r x; do echo \"$x\"; done < f; while read x; do read y; echo \"$x$y\"; done < f")]
    public Task ANulByte_IsSkipped(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(60));
}
