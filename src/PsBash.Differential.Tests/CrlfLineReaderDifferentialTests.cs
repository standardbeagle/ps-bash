using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A line reader treats the CR of a CRLF line ending as part of the ending (intentional-differences.md §CRLF line
/// endings, <c>PsBash.Core.CrLf</c>): on a Windows text file (<c>ab x\r\n</c>) it prints what bash prints for the
/// file's LF copy. Before, <c>grep -c 'x$' &lt; f</c> counted 0, <c>while read -r l … done &lt; f</c> and
/// <c>mapfile -t a &lt; f</c> kept a CR at the end of every line, and <c>sed 's/$/!/' &lt; f</c> printed <c>ab x\r!</c>.
/// <para>
/// Each case is checked twice: <see cref="AssertOracle.EqualAsync"/> pins ps-bash on the LF file to bash, then ps-bash
/// on the CRLF file must print the same bytes and status as on the LF file. Bash itself is not run on the CRLF file:
/// there the CR is data (the deliberate difference).
/// </para>
/// </summary>
public class CrlfLineReaderDifferentialTests
{
    private const string Lf = "cd \"$(mktemp -d)\" || exit; printf 'ab x\\ncd y\\nab x\\n' > f\n";
    private const string Crlf = "cd \"$(mktemp -d)\" || exit; printf 'ab x\\r\\ncd y\\r\\nab x\\r\\n' > f\n";

    private static Task SameAsLfCopyAsync(string command) => SameAsLfAsync(Lf + command, Crlf + command);

    /// <summary><paramref name="crlfScript"/> prints in ps-bash what <paramref name="lfScript"/>, its LF twin, prints in bash.</summary>
    private static async Task SameAsLfAsync(string lfScript, string crlfScript)
    {
        await AssertOracle.EqualAsync(lfScript);
        var lf = await AssertOracle.RunPsBashOnlyAsync(lfScript);
        var crlf = await AssertOracle.RunPsBashOnlyAsync(crlfScript);
        Assert.Equal(lf.Stdout, crlf.Stdout);
        Assert.Equal(lf.ExitCode, crlf.ExitCode);
    }

    [SkippableFact] public Task Grep_DollarAnchor_FromRedirect() => SameAsLfCopyAsync("grep -c 'x$' < f; echo rc=$?");
    [SkippableFact] public Task Grep_DollarAnchor_FromPipe() => SameAsLfCopyAsync("cat f | grep -c 'x$'; cat f | grep 'x$' | cut -c1-9 | od -c");
    [SkippableFact] public Task Grep_DollarAnchor_FromPrintf() =>
        SameAsLfAsync("printf 'ab x\\ncd y\\n' | grep -c 'x$'", "printf 'ab x\\r\\ncd y\\r\\n' | grep -c 'x$'");
    [SkippableFact] public Task ReadLoop_FromHereString() =>
        SameAsLfAsync("while read -r l; do echo \"[$l]\"; done <<< $'ab x\\ncd y'", "while read -r l; do echo \"[$l]\"; done <<< $'ab x\\r\\ncd y\\r'");
    [SkippableFact] public Task ReadLoop_FromRedirect() => SameAsLfCopyAsync("while read -r l; do [[ $l == *x ]] && echo \"hit [$l]\"; done < f");
    [SkippableFact] public Task ReadLoop_FromPipe() => SameAsLfCopyAsync("cat f | while IFS= read -r l; do echo \"[$l]\"; done");
    [SkippableFact] public Task Read_Fields_FromRedirect() => SameAsLfCopyAsync("read -r a b < f; echo \"[$a][$b]\"; { read -r l; read -r m; echo \"[$l][$m]\"; } < f");
    [SkippableFact] public Task Mapfile_FromRedirect() => SameAsLfCopyAsync("mapfile -t a < f; printf '[%s]\\n' \"${a[@]}\"");
    [SkippableFact] public Task Mapfile_FromProcessSub() => SameAsLfCopyAsync("mapfile -t a < <(cat f); printf '[%s]\\n' \"${a[@]}\"");
    [SkippableFact] public Task Sed_DollarAnchor_FromRedirect() => SameAsLfCopyAsync("sed 's/$/!/' < f | cut -c1-9; sed -n '/x$/=' < f");
    [SkippableFact] public Task Awk_LastField_FromRedirect() => SameAsLfCopyAsync("awk '{print $NF \"!\"}' < f; awk '/x$/{n++} END{print n}' < f");
    [SkippableFact] public Task Cut_LastField_FromRedirect() => SameAsLfCopyAsync("cut -d' ' -f2 < f | od -c");
    [SkippableFact] public Task Rev_FromRedirect() => SameAsLfCopyAsync("rev < f | od -c");
    [SkippableFact] public Task UniqCount_FromRedirect() => SameAsLfCopyAsync("sort < f | uniq -c | sed 's/$/|/'");
    [SkippableFact] public Task Nl_FromRedirect() => SameAsLfCopyAsync("nl < f | od -c");
}
