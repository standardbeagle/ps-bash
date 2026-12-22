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
}
