using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A command that passes the lines of a named file through writes them with the ends they have: CRLF, LF, both in one file,
/// and none at the end. REGRESSION: <c>cat f &gt; g</c> and its like dropped the CR of every CRLF. Bytes are compared.
/// </summary>
public class LineEndsAreKeptTests
{
    private const string Setup = "cd \"$(mktemp -d)\" || exit 1; printf 'b x\\r\\na\\r\\n' > crlf; printf 'b x\\r\\na' > nofinal; printf 'c\\r\\nb x\\n\\r\\na\\r\\n' > mixed; printf 'b\\ra\\n' > lone; for f in crlf nofinal mixed lone; do ";
    private const string Show = " > g; od -An -tx1 g; done";

    [SkippableTheory]
    [InlineData("cat $f")]
    [InlineData("cat $f $f")]
    [InlineData("cat -n $f")]
    [InlineData("cat -A $f")]
    [InlineData("cat < $f")]
    [InlineData("cat $f | cat")]
    [InlineData("head -n 9 $f")]
    [InlineData("head -n 1 $f")]
    [InlineData("head -n -1 $f")]
    [InlineData("tail -n 9 $f")]
    [InlineData("tail -n 1 $f")]
    [InlineData("tail -n +2 $f")]
    [InlineData("sort $f")]
    [InlineData("sort -r $f")]
    [InlineData("sort -o s $f; cat s")]
    [InlineData("grep '' $f")]
    [InlineData("grep -n b $f")]
    [InlineData("grep -v b $f")]
    [InlineData("grep -A1 b $f")]
    [InlineData("grep -H b $f")]
    [InlineData("cat $f | grep b")]
    [InlineData("cat $f | sort")]
    [InlineData("cat $f | head -n 1")]
    public Task PassedOnLines_KeepTheirEnds(string command)
        => AssertOracle.EqualAsync(Setup + "{ " + command + "; }" + Show, timeout: TimeSpan.FromSeconds(30));

    private const string BomSetup = "cd \"$(mktemp -d)\" || exit 1; printf '\\357\\273\\277b x\\r\\na\\n' > f; ";

    [SkippableTheory]
    [InlineData("sed s/zz/y/ $f")]
    [InlineData("sed s/b/B/ $f")]
    [InlineData("sed -n p $f")]
    [InlineData("sed p $f")]
    [InlineData("sed 1d $f")]
    [InlineData("sed '1!d' $f")]
    [InlineData("sed -n 's/b/B/p' $f")]
    [InlineData("sed n $f")]
    [InlineData("sed 1q $f")]
    [InlineData("sed '1i top' $f")]
    [InlineData("sed '1a below' $f")]
    [InlineData("sed '1c other' $f")]
    [InlineData("sed = $f")]
    [InlineData("sed y/b/B/ $f")]
    [InlineData("sed 's/\\r$//' $f")]
    [InlineData("sed 's/[[:space:]]*$//' $f")]
    [InlineData("sed 's/[ \\t]*$//' $f")]
    [InlineData("sed N $f")]
    [InlineData("sed 'N;P;D' $f")]
    [InlineData("sed G $f")]
    [InlineData("sed -n l $f")]
    [InlineData("sed 'x;1d' $f")]
    [InlineData("sed s/zz/y/ $f $f")]
    [InlineData("sed s/zz/y/ < $f")]
    [InlineData("cat $f | sed s/b/B/")]
    [InlineData("cp $f i; sed -i s/zz/y/ i; cat < i")]
    [InlineData("cp $f i; sed -i s/b/B/ i; cat < i")]
    [InlineData("cp $f i; sed -i 's/\\r$//' i; cat < i")]
    [InlineData("cp $f i; sed -i 1d i; cat < i")]
    public Task Sed_WritesEachLineWithItsOwnEnd(string command)
        => AssertOracle.EqualAsync(Setup + "{ " + command + "; }" + Show, timeout: TimeSpan.FromSeconds(30));

    // The first line's byte-order mark stays with it, changed or not.
    [SkippableTheory]
    [InlineData("sed s/a/A/ f > g; od -An -tx1 g")]
    [InlineData("sed s/b/B/ f > g; od -An -tx1 g")]
    [InlineData("sed -i s/a/A/ f; od -An -tx1 f")]
    [InlineData("sed -i s/b/B/ f; od -An -tx1 f")]
    [InlineData("sed -i 1d f; od -An -tx1 f")]
    [InlineData("sed -n p f f > g; od -An -tx1 g")]
    public Task Sed_KeepsTheMarkOfAFile(string command) => AssertOracle.EqualAsync(BomSetup + command, timeout: TimeSpan.FromSeconds(30));

    /// <summary>The differences that stay (intentional-differences.md): a script that says nothing about line ends does not
    /// see the CR, so <c>$</c> is before it, and a pattern at the start matches behind a mark.</summary>
    [SkippableTheory]
    [InlineData("printf 'x\\r\\n' > f; sed 's/$/!/' f | od -An -c", "   x   !  \\r  \\n\n", "   x  \\r   !  \\n\n")]
    [InlineData("printf 'x\\r\\n' > f; sed 's/x$/y/' f | od -An -c", "   y  \\r  \\n\n", "   x  \\r  \\n\n")]
    [InlineData("printf '\\357\\273\\277x\\n' > f; sed 's/^x/y/' f | od -An -tx1", " ef bb bf 79 0a\n", " ef bb bf 78 0a\n")]
    public async Task WhereSedDiffersFromBash(string script, string expected, string bash)
    {
        Assert.NotEqual(bash, expected);
        var r = await AssertOracle.RunPsBashOnlyAsync("cd \"$(mktemp -d)\" || exit 1; " + script);
        Assert.Equal(expected, r.Stdout.ReplaceLineEndings("\n"));
    }

    // Whatever writes bytes keeps the mark; `< f` is exact for its reader too.
    [SkippableTheory]
    [InlineData("cat f > g; od -An -tx1 g")]
    [InlineData("cat f f > g; od -An -tx1 g")]
    [InlineData("cat -n f > g; od -An -tx1 g")]
    [InlineData("cat < f > g; od -An -tx1 g")]
    [InlineData("cat f | tee g > h; od -An -tx1 g h")]
    [InlineData("cat f | cat > g; od -An -tx1 g")]
    [InlineData("cat f | /bin/cat > g; od -An -tx1 g | head -c 9")]
    [InlineData("head -n 1 f > g; od -An -tx1 g")]
    [InlineData("tail -n 9 f > g; od -An -tx1 g")]
    [InlineData("tail -n 1 f > g; od -An -tx1 g")]
    [InlineData("head -c 5 f > g; od -An -tx1 g")]
    [InlineData("grep b f > g; od -An -tx1 g")]
    [InlineData("grep -c '^b' < f")]
    [InlineData("cat f | wc -c")]
    [InlineData("cat <(cat f) > g; od -An -tx1 g")]
    [InlineData("cat < <(cat f) > g; od -An -tx1 g")]
    [InlineData("PY=$(command -v python3 || command -v python); $PY -c 'import sys; print(open(sys.argv[1], \"rb\").read())' <(cat f)")]
    [InlineData("cat f | od -An -tx1")]
    [InlineData("cat f | head -c 5 | od -An -tx1")]
    [InlineData("cat f | tail -c 5 | od -An -tx1")]
    [InlineData("cat f | tr b B | od -An -tx1")]
    [InlineData("cat f | md5sum")]
    [InlineData("cat f | base64")]
    [InlineData("printf '\\377\\376x\\0\\n\\0' > u; cat u > g; od -An -tx1 g")]
    public Task AFilesMark_GoesWithItsBytes(string command)
    {
        Skip.If(OperatingSystem.IsWindows() && command.Contains("/bin/cat", StringComparison.Ordinal), "Windows: no /bin/cat");
        return AssertOracle.EqualAsync(BomSetup + command, timeout: TimeSpan.FromSeconds(30));
    }

    /// <summary>The differences that stay: what reads text does not meet the mark, and sort leaves it at the start.</summary>
    [SkippableTheory]
    [InlineData("cat f | grep -c '^b'", "1\n", "0\n")]
    [InlineData("v=$(cat f); echo ${#v}", "5\n", "7\n")]
    [InlineData("cat f | while read -r l; do echo ${#l}; done", "3\n1\n", "5\n1\n")]
    [InlineData("while read -r l; do echo ${#l}; done < <(cat f)", "3\n1\n", "5\n1\n")]
    [InlineData("while read -r l; do echo ${#l}; done < <(cat f) > g; cat g", "3\n1\n", "5\n1\n")]
    [InlineData("grep -c '^b' < <(cat f)", "1\n", "0\n")]
    [InlineData("grep -n b f | od -An -tx1", " 31 3a 62 20 78 0d 0a\n", " 31 3a ef bb bf 62 20 78 0d 0a\n")]
    [InlineData("grep -H b f | od -An -tx1", " 66 3a 62 20 78 0d 0a\n", " 66 3a ef bb bf 62 20 78 0d 0a\n")]
    [InlineData("sort f | od -An -tx1", " ef bb bf 61 0a 62 20 78 0d 0a\n", " 61 0a ef bb bf 62 20 78 0d 0a\n")]
    public async Task WhereAMarkDiffersFromBash(string script, string expected, string bash)
    {
        Assert.NotEqual(bash, expected);
        var r = await AssertOracle.RunPsBashOnlyAsync(BomSetup + script);
        Assert.Equal(expected, r.Stdout.ReplaceLineEndings("\n"));
    }
}
