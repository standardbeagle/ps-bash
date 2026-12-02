using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Behavioral-parity tests for the REFACTOR-2 migration of
/// Invoke-BashCommand from PsBash.psm1 to a binary cmdlet
/// (PsBash.Cmdlets.dll).
///
/// Oracle: the psm1 function. It accepted any <c>-</c>-prefixed token as a
/// flag; verbose iff <c>-v</c> or <c>-V</c> was present; for each operand it
/// emitted (only under verbose) the alias definition / function name /
/// source of <c>Get-Command NAME</c>; on a miss it set <c>$LASTEXITCODE = 1</c>
/// and returned.
///
/// Applicable failure-surface axes (Directive 3): missing target (axis 14),
/// quoting / injection (axis 12). Streaming / signal axes do not apply —
/// command is in-process metadata lookup, no pipeline.
/// </summary>
public class InvokeBashCommandCommandTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public InvokeBashCommandCommandTests(SharedPwshFixture fixture, Xunit.Abstractions.ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private System.Collections.ObjectModel.Collection<System.Management.Automation.PSObject> RunRaw(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        return Invoke(pwsh, script);
    }

    /// <summary>
    /// Runs <paramref name="script"/> and records how the call ended (state, elapsed, record count, error records) in the
    /// test output, which xunit prints for a failing test. Windows fleet s22f: five tests here got NO output (even
    /// <c>--help</c>) beside the parallel suite and passed alone; an empty result said nothing about why.
    /// </summary>
    private System.Collections.ObjectModel.Collection<System.Management.Automation.PSObject> Invoke(
        System.Management.Automation.PowerShell pwsh, string script)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var results = pwsh.AddScript(script).Invoke();
        _output.WriteLine($"[{script}] state={pwsh.InvocationStateInfo.State} {clock.ElapsedMilliseconds} ms " +
                          $"records={results.Count} hadErrors={pwsh.HadErrors}" +
                          (pwsh.InvocationStateInfo.Reason is { } why ? $" reason={why.GetType().Name}: {why.Message}" : ""));
        foreach (var e in pwsh.Streams.Error)
            _output.WriteLine($"  error: {e.Exception?.GetType().Name}: {e} @ {e.InvocationInfo?.MyCommand?.Name}");
        return results;
    }

    private string[] RunLines(string script)
    {
        return RunRaw(script)
            .Select(o =>
            {
                if (o == null) return "";
                var bt = o.Properties["BashText"]?.Value as string;
                return bt ?? o.ToString() ?? "";
            })
            .ToArray();
    }

    private (string[] lines, int exitCode) RunAndCaptureExit(string script)
    {
        var pwsh = _fixture.AcquireFresh();

        var results = Invoke(pwsh, script);
        pwsh.Commands.Clear();

        var lines = results
            .Select(o =>
            {
                if (o == null) return "";
                var bt = o.Properties["BashText"]?.Value as string;
                return bt ?? o.ToString() ?? "";
            })
            .ToArray();

        var exitRes = pwsh.AddScript("$global:LASTEXITCODE").Invoke();
        int exit = 0;
        if (exitRes.Count > 0 && exitRes[0]?.BaseObject is int code) exit = code;

        return (lines, exit);
    }

    [Theory]
    [InlineData("Invoke-BashCommand '[' '-n' 'x' ']'", 0)]
    [InlineData("Invoke-BashCommand '[' 'a' '=' 'b' ']'", 1)]
    [InlineData("Invoke-BashCommand '[' '-z' '' '-a' '(' '!' '-z' 'x' ')' ']'", 0)]
    [InlineData("Invoke-BashCommand '[' '-n' 'x'", 2)]
    public void Command_Bracket_RunsTheBracketFormOfTest(string script, int expected)
    {
        // `[` is a wildcard character to Get-Command ("[: command not found"), and reached through the resolved
        // CommandInfo it ran as plain `test`, where the closing `]` is an operand ("too many arguments").
        var (_, exit) = RunAndCaptureExit(script);
        Assert.Equal(expected, exit);
    }

    [Fact]
    public void Command_DashV_KnownCmdlet_EmitsSource()
    {
        // Get-Item is a real PowerShell cmdlet — Get-Command resolves it with
        // CommandType=Cmdlet, oracle emits $cmd.Source under -v.
        var lines = RunLines("Invoke-BashCommand -v Get-Item");
        Assert.Single(lines);
        // Source is a string (module name or empty for built-ins) — assert it
        // came through as a typed BashText line, not null.
        Assert.NotNull(lines[0]);
    }

    [Fact]
    public void Command_DashV_Keyword_PrintsTheKeyword()
    {
        var lines = RunLines("Invoke-BashCommand -v for");
        Assert.Single(lines);
        Assert.Equal("for", lines[0]);
    }

    [Fact]
    public void Command_DashCapitalV_Builtin_DescribesIt()
    {
        var lines = RunLines("Invoke-BashCommand -V echo");
        Assert.Single(lines);
        Assert.Equal("echo is a shell builtin", lines[0]);
    }

    [Fact]
    public void Command_DashV_PsBashCommand_EmitsItsBashNameNotTheCmdlet()
    {
        // `ls` is the runtime's own ls (an alias to Invoke-BashLs). bash prints a name it can run
        // (`$(command -v ls)` must still be ls); the cmdlet name is an internal detail.
        var lines = RunLines("Invoke-BashCommand -v ls");
        Assert.Single(lines);
        Assert.Equal("ls", lines[0]);
    }

    [Fact]
    public void Command_DashV_EveryLineIsNewlineTerminated()
    {
        // Regression: the lines were emitted NoTrailingNewline, so `command -v a b` printed "ab" with no
        // separator and `x=$(command -v a); echo after` glued onto the next output.
        var output = RunRaw("Invoke-BashCommand -v ls cat");
        Assert.Equal(2, output.Count);
        Assert.All(output, o => Assert.NotEqual(true, o.Properties["NoTrailingNewline"]?.Value));
    }

    [Fact]
    public void Command_DashV_MissingName_NoOutputExitOne()
    {
        // The oracle: not found → set $LASTEXITCODE = 1 and return early.
        var (lines, exit) = RunAndCaptureExit(
            "Invoke-BashCommand -v definitely_not_a_real_command_xyz");
        Assert.Empty(lines);
        Assert.Equal(1, exit);
    }

    [Fact]
    public void Command_BigV_PsBashCommand_EmitsItsBashName()
    {
        // A DIRECT call: the case-insensitive binder collapses -V onto the V switch and the invocation-text
        // probe sees `-V`, so this is the -V form: `type`'s sentence, with the bash NAME as the "path".
        var lines = RunLines("Invoke-BashCommand -V ls");
        Assert.Single(lines);
        Assert.Equal("ls is ls", lines[0]);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("eval")]
    [InlineData("export")]
    public void Command_DashV_BuiltinTheEmitterImplements_PrintsItsName(string name)
    {
        // `true`/`eval` have no PowerShell command behind them (the emitter writes them inline), so a lookup by
        // Get-Command alone printed nothing, status 1. bash: `command -v true` prints `true`.
        var (lines, exit) = RunAndCaptureExit("Invoke-BashCommand -v " + name);
        Assert.Equal(new[] { name }, lines);
        Assert.Equal(0, exit);
    }

    [Fact]
    public void Command_DashCapitalV_MissingName_ReportsNotFoundOnStderr()
    {
        // bash: `command -V nosuch` writes "command: nosuch: not found" to stderr, status 1 (-v stays silent).
        var pwsh = _fixture.AcquireFresh();
        var results = pwsh.AddScript("Invoke-BashCommand -V missing_xyzzy_q").Invoke();
        Assert.Empty(results);
        Assert.Contains(pwsh.Streams.Error, e => e.ToString().Contains("command: missing_xyzzy_q: not found"));
    }

    [Fact]
    public void Command_NoVerbose_KnownName_RunsTheCommand()
    {
        // Without -v / -V this is the run form (`command echo hi` prints hi). The psm1 oracle
        // never executed the wrapped command (it only looked it up); the bash builtin does.
        var lines = RunLines("Invoke-BashCommand echo hi");
        Assert.Single(lines);
        Assert.Equal("hi", lines[0].TrimEnd('\n'));
    }

    [Fact]
    public void Command_DirectCall_DeclaredSwitchesStillWork()
    {
        // Pester / interactive PowerShell binds -v and -p to the declared decoy switches; they are
        // re-injected ahead of the operands (`-pv` needs the quoted form, the binder eats bare -pv).
        Assert.Equal("ls", RunLines("Invoke-BashCommand -v ls")[0]);
        Assert.Equal("ls", RunLines("Invoke-BashCommand -p -v ls")[0]);
        Assert.Equal("ls", RunLines("Invoke-BashCommand '-pv' ls")[0]);
    }

    /// <summary>
    /// `command -p` searches the default PATH (bash: confstr(_CS_PATH), `/bin:/usr/bin` on glibc), not $PATH. It was
    /// accepted and ignored, so `command -pv getconf` printed the $PATH hit (`/usr/bin/getconf` on a PATH listing
    /// /usr/bin first; bash on glibc prints `/bin/getconf`). getconf: a program ps-bash has no command of its own for.
    /// </summary>
    [SkippableFact]
    public void Command_DashP_LooksAProgramUpInTheDefaultPath()
    {
        Skip.If(OperatingSystem.IsWindows(), "getconf is a Unix program");
        var expected = PsBash.Core.ExecutableLookup.Find("getconf", PsBash.Core.Platform.SystemTools.DefaultPathDirectories);
        Skip.If(expected is null, "no getconf in the default PATH");

        Assert.Equal(expected, RunLines("Invoke-BashCommand '-pv' getconf")[0].TrimEnd('\n'));
        var (lines, exit) = RunAndCaptureExit("Invoke-BashCommand '-p' getconf '-a'");
        Assert.Equal(0, exit);
        Assert.NotEmpty(lines);
    }

    [Fact]
    public void Command_DashP_MissingProgram_IsCommandNotFound()
    {
        var (lines, exit) = RunAndCaptureExit("Invoke-BashCommand '-p' 'psbash-no-such-prog-x'");
        Assert.Equal(127, exit);
        Assert.Empty(lines);
        var (vlines, vexit) = RunAndCaptureExit("Invoke-BashCommand '-pv' 'psbash-no-such-prog-x'");
        Assert.Equal(1, vexit);
        Assert.Empty(vlines);
    }

    [Fact]
    public void Command_DashP_PsBashCommandStillRuns()
    {
        // bash: `command -p echo x` runs the builtin; the runtime's own commands answer before any PATH.
        Assert.Equal("ls", RunLines("Invoke-BashCommand '-pv' ls")[0]);
    }

    [Fact]
    public void Command_DashV_BashFunction_EmitsName()
    {
        // Show-BashHelp is a psm1 function — Get-Command reports it as a
        // function, oracle emits $cmd.Name.
        var lines = RunLines("Invoke-BashCommand -v Show-BashHelp");
        Assert.Single(lines);
        Assert.Equal("Show-BashHelp", lines[0]);
    }

    [Fact]
    public void Command_DashV_MultipleOperands_EmitsEachInOrder()
    {
        // Two operands, both resolvable — emit definition/name/source in
        // sequence.
        var lines = RunLines("Invoke-BashCommand -v ls cat");
        Assert.Equal(2, lines.Length);
        Assert.Equal("ls", lines[0]);
        Assert.Equal("cat", lines[1]);
    }

    [Fact]
    public void Command_DashV_MissingOperand_IsSkippedAndTheRestStillResolve()
    {
        // bash 5.2: `command -v nosuch bash` prints bash's path and exits 0 — a miss prints nothing and
        // does not stop the scan; the status is 1 only when NOTHING resolved.
        var (lines, exit) = RunAndCaptureExit(
            "Invoke-BashCommand -v missing_xyzzy_zzz ls");
        Assert.Equal(new[] { "ls" }, lines);
        Assert.Equal(0, exit);
    }

    [Fact]
    public void Command_DashV_AllOperandsMissing_ExitOne()
    {
        var (lines, exit) = RunAndCaptureExit(
            "Invoke-BashCommand -v missing_xyzzy_a missing_xyzzy_b");
        Assert.Empty(lines);
        Assert.Equal(1, exit);
    }

    [Fact]
    public void Command_ViaAlias_Works()
    {
        // The `command` alias (declared in psm1) must resolve to the cmdlet.
        var lines = RunLines("command -v ls");
        Assert.Single(lines);
        Assert.Equal("ls", lines[0]);
    }

    [Fact]
    public void Command_HelpFlag_EmitsUsage()
    {
        var lines = RunLines("Invoke-BashCommand --help");
        Assert.NotEmpty(lines);
        Assert.Contains(lines, l => l.Contains("command", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Command_NoArgs_NoOutput()
    {
        // The oracle's loop iterates zero operands → no output, no error,
        // exit stays 0.
        var (lines, exit) = RunAndCaptureExit("Invoke-BashCommand");
        Assert.Empty(lines);
        Assert.Equal(0, exit);
    }

    // `set -o errexit; command time -f '%e %M' true` (oils shell-bugs "./configure idiom") stopped on time's report:
    // the stderr record re-written from the nested call went out under the caller's Stop preference.
    [Fact]
    public void Command_InnerStderr_UnderStopPreference_DoesNotTerminate()
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            // In a child scope: a Stop preference left in the shared runspace breaks the fixture's reset.
            "& { $ErrorActionPreference = 'Stop'; Invoke-BashCommand time '-f' 'fmt=%x' true; 'after' }");

        Assert.Equal(0, r.ExitCode);
        Assert.Contains("fmt=0", r.Stderr);
        Assert.Contains("after", r.Lines);
    }

    // ---- injection probe (Directive 12) ----

    [Fact]
    public void Command_NameWithScriptblockChars_TreatedAsLiteralName()
    {
        // A command name containing $() / ; must not be re-parsed as
        // PowerShell. ResolveCommand binds the name as a parameter through
        // InvokeCommand.InvokeScript("param($n) Get-Command $n ...", name)
        // — the $n binding is a string literal, no nested evaluation.
        //
        // Asserts: pwsh.Invoke() returns normally (no RuntimeException
        // carrying "pwn") AND the name lands in the not-found branch
        // (zero success-pipeline objects, exit 1). Negative-assertion is the
        // security probe per the playbook.
        var (lines, exit) = RunAndCaptureExit(
            "Invoke-BashCommand -v '$(throw \"pwn\")'");
        Assert.Empty(lines);
        Assert.Equal(1, exit);
    }
}
