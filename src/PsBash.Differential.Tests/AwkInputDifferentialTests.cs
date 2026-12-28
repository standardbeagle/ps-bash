using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// What awk reads: the walk over <c>ARGV</c> and records cut at <c>RS</c>, against gawk 5.2.1. REGRESSION, silent unless
/// noted: <c>RS</c> was ignored; <c>nextfile</c> was <c>next</c>; <c>ARGV</c> / <c>ARGC</c> did not exist; <c>END</c> ran after a file
/// that could not be opened; the text of a group in <c>-F'(a|b)'</c> became a field; and (with an error) <c>var=value</c>,
/// <c>-</c> and <c>/dev/stdin</c> were file names, a directory ended the run with status 2.
/// </summary>
public class AwkInputDifferentialTests
{
    private const string Files = "cd \"$(mktemp -d)\"; printf 'a 1\\nb 2\\n' > f; printf 'c 3\\nd 4\\n' > g; mkdir d; ";

    private static Task Eq(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(60));

    [SkippableTheory]
    [InlineData("awk '{print v, $1}' v=1 f v=2 g")]
    [InlineData("echo x:y | awk '{print $2, v}' FS=: v=3")]
    [InlineData("echo x y | awk '{$1=$1; print}' OFS='\\t'")]
    [InlineData("awk 'BEGIN{print \"[\" v \"]\"} END{print v}' v=3 < /dev/null")]
    [InlineData("awk 'END{print v, NR}' f v=9")]
    [InlineData("echo z | awk 'END{print v, NR}' v=1 - v=2")]
    [InlineData("awk '{print v}' v='a\\nb' f")]
    [InlineData("awk 'BEGIN{getline; print $0, v}' v=3 f")]
    [InlineData("cp f 1a=b; awk '{print}' 1a=b; cp f a=b; awk '{print}' ./a=b")]
    public Task AnOperandMayBeAnAssignment(string command) => Eq(Files + command);

    [SkippableTheory]
    [InlineData("awk 'BEGIN{for(i=0;i<ARGC;i++) print i, ARGV[i]}' x y=1 -z")]
    [InlineData("awk 'BEGIN{ARGV[1]=\"\"} {print}' f g")]
    [InlineData("awk 'BEGIN{delete ARGV[1]} {print}' f g")]
    [InlineData("awk 'BEGIN{ARGC=2} {print}' f g")]
    [InlineData("awk 'BEGIN{ARGV[ARGC++]=\"g\"} {print FILENAME, FNR, NR}' f")]
    [InlineData("echo x | awk 'BEGIN{ARGV[1]=ARGV[2]=\"\"} {print}' f g")]
    [InlineData("echo x | awk '{print ARGV[0], ARGC}'")]
    public Task Argv_IsReadAsItIsThen(string command) => Eq(Files + command);

    [SkippableTheory]
    [InlineData("echo x | awk '{print FILENAME, $0} END{print \"e\"}' f - g")]
    [InlineData("echo x | awk '{print FILENAME, $0} END{print \"e\"}' -")]
    [InlineData("echo x | awk '{print FILENAME, $0} END{print \"e\"}' /dev/stdin")]
    [InlineData("echo x | awk '{print \"[\" FILENAME \"]\"} END{print FILENAME}'")]
    [InlineData("awk 'FNR==1{print FILENAME, $0; nextfile} {print \"no\"}' f g")]
    [InlineData("printf '1\\n2\\n3\\n' | awk '{print; nextfile} END{print NR}'")]
    public Task Inputs(string command) => Eq(Files + command);

    // gawk names the program line in these messages (documented difference), so only the output and the status count.
    [SkippableTheory]
    [InlineData("awk '{print} END{print \"e\"}' f d g 2>/dev/null; echo $?")]
    [InlineData("awk '{print} END{print \"e\"}' f nofile g 2>/dev/null; echo $?")]
    [InlineData("awk 'END{print \"e\"}' nofile; echo $?")]
    [InlineData("awk 'BEGIN{print 1}' nofile; echo $?")]
    public Task AnInputThatCannotBeRead(string command) => Eq(Files + command);

    [SkippableTheory]
    [InlineData("printf 'a\\n\\n\\nb\\nc\\n\\n' | awk -v RS= '{print NR\": \"$0\"|\" NF}'")]
    [InlineData("printf '\\n\\nx y\\nz\\n' | awk 'BEGIN{RS=\"\"; FS=\":\"} {print NF, $2}'")]
    [InlineData("printf 'k=1\\nl=2\\n\\nk=3\\n' > p; awk 'BEGIN{RS=\"\"; FS=\"[=]+\"} {for(i=1;i<=NF;i++) printf \"<%s>\", $i; print \"\"}' p")]
    [InlineData("printf 'k=1\\nl=2\\n\\nk=3\\n' | awk 'BEGIN{RS=\"\"; FS=\"\\t\"} {for(i=1;i<=NF;i++) printf \"<%s>\", $i; print \"\"}'")]
    [InlineData("printf 'a;b;c' | awk -v RS=';' '{print NR\": \"$0}'")]
    [InlineData("printf 'a;b;c;' > p; awk '{print NR\": \"$0}' RS=';' p")]
    [InlineData("printf 'a\\nb\\n' | awk 'BEGIN{RS=\";\"} {print NR\": \"$0}'")]
    [InlineData("printf 'a1b22c' | awk -v RS='[0-9]+' '{print NR\": \"$0\"/\"RT}'")]
    [InlineData("printf 'one--two\\n--three' | awk -v RS='--' '{print NR\": \"$0}'")]
    [InlineData("printf 'a\\nb;c\\nd;e' > p; awk 'NR==1{RS=\";\"} {print NR\": \"$0}' p")]
    [InlineData("printf 'a;b;c' > p; awk 'BEGIN{RS=\";\"; while((getline l < \"p\") > 0) print \"[\" l \"]\"}'")]
    [InlineData("awk 'BEGIN{RS=\";\"; while((\"printf \\\"a;b\\\"\" | getline l) > 0) print \"[\" l \"]\"}'")]
    [InlineData("printf 'a|b|c\\n' | awk -v RS='|' 'END{print NR}'")]
    [InlineData("printf 'a b\\n\\nc d\\n' | awk 1 ORS='|'")]
    public Task Records_AreCutAtRs(string command) => Eq("cd \"$(mktemp -d)\"; " + command);

    // An output without a final newline was given one.
    [SkippableTheory]
    [InlineData("printf 'a\\nb\\n' | awk '{printf \"%s \", $1}' | wc -c")]
    [InlineData("printf 'a\\nb\\n' | awk '{printf \"%s,\", $1}'; echo end")]
    [InlineData("awk 'BEGIN{printf \"x\"}' > f; wc -c < f; x=$(awk 'BEGIN{printf \"p\\nq\"}'); echo \"[$x]\"")]
    [InlineData("awk 'BEGIN{printf \"x\"; system(\"printf y\"); printf \"z\"}' | od -An -c")]
    [InlineData("awk 'BEGIN{printf \"a\"; print \"b\"; printf \"c\"}' | od -An -c")]
    public Task TheLastPiece_GetsNoNewline(string command) => Eq("cd \"$(mktemp -d)\"; " + command);

    [SkippableTheory]
    [InlineData("echo 1a2b3 | awk -F'(a|b)' '{print NF, $2, $3}'")]
    [InlineData("echo 1a2b3 | awk '{n = split($0, p, /(a)|(b)/); print n, p[2], p[3]}'")]
    [InlineData("echo abc | awk -F'x*' '{print NF, $1}'")]
    public Task AGroupInASeparator_IsNoField(string command) => Eq(command);

    /// <summary><c>RS="\r\n"</c> on Windows text.</summary>
    [SkippableTheory]
    [InlineData("printf 'a\\r\\nb\\r\\n' | awk 'BEGIN{RS=\"\\r\\n\"}{print NR\": \"$0}'")]
    [InlineData("printf 'a\\r\\nb\\r\\n' > f; awk -v 'RS=\\r\\n' '{print NR\": \"$0}' f")]
    [InlineData("printf 'a\\r\\nb\\r\\n\\r\\nc\\r\\n' > f; awk -v 'RS=\\r?\\n' '{print NR\": \"$0}' f")]
    public Task ACrLfSeparator_CutsCrLfInput(string command) => Eq("cd \"$(mktemp -d)\"; " + command);

    /// <summary>An empty operand is skipped, so with no other one stdin is read.</summary>
    [SkippableTheory]
    [InlineData("echo hi | awk '{print}' ''")]
    [InlineData("echo hi | awk '{print v $0}' v=1 ''")]
    public Task AnEmptyOperand_LeavesStdin(string command) => Eq(command);
}
