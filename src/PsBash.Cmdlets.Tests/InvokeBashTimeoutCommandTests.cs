using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// GNU <c>timeout DURATION COMMAND</c>. Windows ships its own timeout.exe (a keypress wait), so the name must reach
/// the cmdlet. Oracle: coreutils timeout 9.x (exit 124 on expiry, 125 for a usage error, the command's status otherwise).
/// </summary>
public class InvokeBashTimeoutCommandTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public InvokeBashTimeoutCommandTests(SharedPwshFixture fixture) => _fixture = fixture;

    private CmdResult Run(string script) => CmdResult.Run(_fixture.AcquireFresh(), script);

    [Theory]
    [InlineData("5", 5.0)]
    [InlineData("0.5", 0.5)]
    [InlineData("2s", 2.0)]
    [InlineData("1m", 60.0)]
    [InlineData("1h", 3600.0)]
    [InlineData("1d", 86400.0)]
    [InlineData("0", 0.0)]
    public void ParseDuration_AcceptsNumbersWithAnOptionalUnit(string text, double seconds)
        => Assert.Equal(seconds, InvokeBashTimeoutCommand.ParseDuration(text)!.Value.TotalSeconds, 3);

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("5x")]
    [InlineData("NaN")]
    public void ParseDuration_RejectsMalformedIntervals(string text)
        => Assert.Null(InvokeBashTimeoutCommand.ParseDuration(text));

    [Fact]
    public void Parse_OptionsThenDurationThenCommand_KeepsTheCommandVerbatim()
    {
        Assert.True(InvokeBashTimeoutCommand.Parse(new[] { "--preserve-status", "-k", "1", "-s", "KILL", "2", "grep", "-v", "x" }, out var o, out _));
        Assert.True(o.PreserveStatus);
        Assert.Equal(new[] { "grep", "-v", "x" }, o.Command);
    }

    [Theory]
    [InlineData("")]
    [InlineData("5")]
    [InlineData("abc true")]
    [InlineData("--bogus 5 true")]
    public void Parse_UsageErrors_AreRefused(string args)
        => Assert.False(InvokeBashTimeoutCommand.Parse(args.Split(' ', StringSplitOptions.RemoveEmptyEntries), out _, out _));

    // Oracle (coreutils 9.4): every spelling of -k/-s is validated, exit 125. REGRESSION: `--kill-after=x` and
    // `--signal=FOO` were skipped unchecked (and `-kx`/`-sKILL` were "invalid option").
    [Theory]
    [InlineData("--kill-after=x 1 true", "invalid time interval ‘x’")]
    [InlineData("--kill-after x 1 true", "invalid time interval ‘x’")]
    [InlineData("-k x 1 true", "invalid time interval ‘x’")]
    [InlineData("-kx 1 true", "invalid time interval ‘x’")]
    [InlineData("-k -1 1 true", "invalid time interval ‘-1’")]
    [InlineData("--signal=FOO 1 true", "‘FOO’: invalid signal")]
    [InlineData("-s FOO 1 true", "‘FOO’: invalid signal")]
    [InlineData("-s 99 1 true", "‘99’: invalid signal")]
    [InlineData("--kill-after", "option '--kill-after' requires an argument")]
    public void Parse_InvalidKillAfterOrSignal_EverySpelling_IsRefused(string args, string message)
    {
        Assert.False(InvokeBashTimeoutCommand.Parse(args.Split(' '), out _, out var error));
        Assert.Equal(message, error);
    }

    [Theory]
    [InlineData("--kill-after=1s 1 true")]
    [InlineData("-k1 1 true")]
    [InlineData("-sKILL 1 true")]
    [InlineData("--signal=sigterm 1 true")]
    [InlineData("--signal 0 1 true")]
    public void Parse_ValidKillAfterOrSignal_EverySpelling_IsAccepted(string args)
    {
        Assert.True(InvokeBashTimeoutCommand.Parse(args.Split(' '), out var o, out _));
        Assert.Equal(new[] { "true" }, o.Command);
    }

    [Fact]
    public void Timeout_KillAfterEqualsInvalid_Exits125()
        => Run("Invoke-BashTimeout '--kill-after=x' 1 true").AssertFailed(125, "timeout: invalid time interval ‘x’");

    [Theory]
    [InlineData("a b", "'a b'")]
    [InlineData("it's", "'it'\\''s'")]
    [InlineData("$(whoami)", "'$(whoami)'")]
    [InlineData("plain-word_1.txt", "plain-word_1.txt")]
    [InlineData("", "''")]
    public void ShellQuote_QuotesOnlyWhatNeedsIt(string word, string quoted)
        => Assert.Equal(quoted, InvokeBashTimeoutCommand.ShellQuote(word));

    [Fact]
    public void Run_CommandFinishesInTime_PassesItsOutputAndStatus()
        => Run("Invoke-BashTimeout 10 echo 'a b'").AssertSuccess();

    [Fact]
    public void Run_CommandOutlastsTheBudget_ExitsWith124()
        => Run("Invoke-BashTimeout 0.3 sleep 10").AssertFailed(124, "");

    [Fact]
    public void Run_PreserveStatus_ReportsTheTerminationSignalStatus()
        => Run("Invoke-BashTimeout '--preserve-status' 0.3 sleep 10").AssertFailed(143, "");

    [Fact]
    public void Run_UsageError_Is125()
        => Run("Invoke-BashTimeout abc true").AssertFailed(125, "timeout: invalid time interval");

    /// <summary>
    /// REGRESSION: with stderr NOT redirected the nested pipeline's error records stayed in its own error stream and
    /// were dropped, so `timeout 8 cat nofile` printed nothing (only `2&gt;err.txt` captured the message). GNU timeout
    /// leaves the child's stderr on the script's.
    /// </summary>
    [Theory]
    [InlineData("Invoke-BashTimeout 8 cat psbash-no-such-file", 1, "cat: psbash-no-such-file: No such file or directory")]
    [InlineData("Invoke-BashTimeout 8 awk '{print}' psbash-no-such-file", 2, "psbash-no-such-file")]
    public void Run_ChildStderr_ReachesTheCallersStderr(string script, int exit, string message)
        => Run(script).AssertFailed(exit, message);

    /// <summary>
    /// REGRESSION: a PROGRAM's stderr stays stderr. Capturing the nested pipeline's errors with a bare merge made the
    /// program look like `prog 2&gt;&amp;1` (StderrMerge.JoinsStdout), so it got one pipe for fd 1 and 2 and its stderr
    /// came back on stdout (`timeout 20 bash -c …` printed the inner launcher's debug line on stdout). A real program
    /// by path: `sh` alone is ps-bash's own and spawns nothing.
    /// </summary>
    [SkippableFact]
    public void Run_ProgramStderr_StaysOffStdout()
    {
        Skip.IfNot(File.Exists("/bin/sh"), "needs a POSIX /bin/sh program");
        var r = Run("Invoke-BashTimeout 8 /bin/sh -c 'echo out; echo err >&2; exit 3'").AssertFailed(3, "err");
        Assert.Equal("out", r.Stdout.TrimEnd('\n'));
    }

    [Fact]
    public void Run_InjectionInTheOperand_StaysALiteralArgument()
        => Run("Invoke-BashTimeout 10 echo '$(exit 9); `id`'").AssertSuccess();
}