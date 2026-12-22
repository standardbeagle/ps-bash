using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// In a here-document with an unquoted delimiter a backslash at the end of a line joins it to the next one; ps-bash
/// wrote both the backslash and the newline into the output.
/// </summary>
public class HereDocContinuationTests
{
    private static Task Eq(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(30));

    [SkippableFact]
    public Task UnquotedDelimiter_JoinsLines()
        => Eq("x=v\ncat <<EOF\nRUN a \\\n  b $x\nkeep \\\\\nend\nlong $\\\nx \\$x\nEOF\n"
            + "cat <<-EOF\n\tone \\\n\ttwo\n\tEOF\necho after");

    [SkippableFact]
    public Task JoinedLine_IsNotTheDelimiter()
        => Eq("cat <<EOF\nfoo \\\nEOF\nmore\nEOF\necho after");

    [SkippableFact]
    public Task QuotedDelimiter_KeepsTheBackslash()
        => Eq("cat <<'EOF'\na \\\nEOF\necho \"$(cat <<'E'\nit's \\\nE\n)\"; echo \"$(cat <<E\np \\\nq\nE\n)\"");
}
