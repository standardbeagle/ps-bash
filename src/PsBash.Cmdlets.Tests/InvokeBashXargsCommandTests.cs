using System.Collections.ObjectModel;
using System.Management.Automation;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Behavioral-parity tests for the REFACTOR-2 migration of Invoke-BashXargs
/// from PsBash.psm1 to a binary cmdlet (PsBash.Cmdlets.dll).
///
/// Oracle: the psm1 <c>Invoke-BashXargs</c> function. The original oracle
/// supported <c>-0</c>, <c>-I REPLACE</c>, <c>-n N</c>, <c>--</c>; this
/// cmdlet preserves those byte-for-byte and adds <c>-r</c>, <c>-t</c>,
/// <c>-L N</c>, <c>-P N</c> (no-op), <c>-p</c> (no-op).
///
/// Failure-surface axes (Directive 3): empty input (<c>-r</c> skip),
/// missing target (no command → error), quoting/injection (Directive 12 —
/// substitution value containing <c>$()</c>).
/// </summary>
public class InvokeBashXargsCommandTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public InvokeBashXargsCommandTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
    }

    private (Collection<PSObject> Result, IList<ErrorRecord> Errors) Run(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript(script).Invoke();
        pwsh.Commands.Clear();

        var errs = pwsh.Streams.Error.ToArray();
        return (result, errs);
    }

    private static string JoinBashText(Collection<PSObject> objects)
    {
        var parts = new List<string>();
        foreach (var o in objects)
        {
            if (o == null) continue;
            var baseObj = o.BaseObject;
            if (baseObj is string s) { parts.Add(s); continue; }
            var bp = o.Properties["BashText"];
            if (bp != null && bp.Value != null) { parts.Add(bp.Value.ToString() ?? ""); continue; }
            parts.Add(o.ToString());
        }
        return string.Join("\n", parts);
    }

    // Oracle (findutils 4.9): every long value option takes `--name=V` or `--name V`. REGRESSION: `--max-procs=2`
    // was taken as the COMMAND ("xargs: --max-procs=1: No such file or directory", exit 127).
    [Theory]
    [InlineData("'--max-procs=2' echo", "1 2")]
    [InlineData("'--max-procs' 2 echo", "1 2")]
    [InlineData("'-P' 2 echo", "1 2")]
    [InlineData("'-P2' echo", "1 2")]
    [InlineData("'--max-args=1' echo", "1\n2")]
    [InlineData("'--max-args' 1 echo", "1\n2")]
    [InlineData("'--replace' echo 'x{}y'", "x1y\nx2y")]
    [InlineData("'--replace=@' echo 'x@y'", "x1y\nx2y")]
    [InlineData("'--max-lines' echo", "1\n2")]
    [InlineData("'--max-lines=2' echo", "1 2")]
    public void Xargs_LongValueOptions_BothSpellings(string args, string expected)
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            $"\"1`n2`n\" | Invoke-BashXargs {args} | ForEach-Object {{ if ($_.PSObject.Properties['BashText']) {{ \"$($_.BashText)\".TrimEnd(\"`n\") }} else {{ \"$_\" }} }}")
            .AssertSuccess();
        Assert.Equal(expected, string.Join("\n", r.Lines));
    }

    [Theory]
    [InlineData("'--max-procs=x' echo", "xargs: invalid number \"x\" for -P option")]
    [InlineData("'-P' x echo", "xargs: invalid number \"x\" for -P option")]
    [InlineData("'--max-procs=-1' echo", "xargs: value -1 for -P option should be >= 0")]
    public void Xargs_BadMaxProcs_IsAUsageError(string args, string message)
        => CmdResult.Run(_fixture.AcquireFresh(), $"'1' | Invoke-BashXargs {args}").AssertFailed(1, message, "Try 'xargs --help'");

    [Theory]
    [InlineData(new[] { "--max-procs=4", "echo" }, 0, "-P4")]
    [InlineData(new[] { "--max-procs", "4", "echo" }, 1, "-P4")]
    [InlineData(new[] { "-P", "4" }, 1, "-P4")]
    [InlineData(new[] { "--replace" }, 0, "-I{}")]
    [InlineData(new[] { "--max-lines" }, 0, "-L1")]
    [InlineData(new[] { "--delimiter=," }, 0, "-d,")]
    public void NormalizeLongOption_JoinsToTheShortForm(string[] args, int nextIndex, string joined)
    {
        int i = 0;
        Assert.Equal(joined, InvokeBashXargsCommand.NormalizeLongOption(args, ref i));
        Assert.Equal(nextIndex, i);
    }

    [Fact]
    public void Xargs_BasicEcho_PassesItemsAsArgs()
    {
        // echo a b c | xargs echo  → "a b c"
        var (result, _) = Run("'a b c' | Invoke-BashXargs echo");
        var joined = JoinBashText(result);
        Assert.Contains("a b c", joined);
    }

    [Fact]
    public void Xargs_DashN1_RunsCommandOncePerItem()
    {
        // With -n 1, each input line spawns its own echo invocation.
        var (result, _) = Run("@('a','b','c') | Invoke-BashXargs -n 1 echo");
        var joined = JoinBashText(result);
        Assert.Contains("a", joined);
        Assert.Contains("b", joined);
        Assert.Contains("c", joined);
    }

    [Fact]
    public void Xargs_WhitespaceInput_SplitsOnBlanksLikeGnu()
    {
        // Regression: a SINGLE input line with space-separated tokens must split
        // into separate items (GNU xargs default = whitespace-delimited), so
        // `-n 1` runs once per token. The old newline-only split merged them
        // into one item, so `-n 1` produced a single `echo a b c`.
        // Oracle: `printf "a b c\n" | xargs -n1 echo` -> "a\nb\nc".
        var (result, _) = Run("'a b c' | Invoke-BashXargs -n 1 echo");
        var joined = JoinBashText(result);
        Assert.Equal("a\nb\nc", joined);          // three separate invocations
        Assert.DoesNotContain("a b c", joined);   // NOT one merged invocation
    }

    [Fact]
    public void Xargs_MixedBlanksAndNewlines_SplitIntoAllItems()
    {
        // Tabs, spaces, and newlines are all item separators by default.
        var (result, _) = Run("\"a b\tc\nd\" | Invoke-BashXargs -n 1 echo");
        var joined = JoinBashText(result);
        Assert.Equal("a\nb\nc\nd", joined);
    }

    [Fact]
    public void Xargs_DashIReplace_SubstitutesTokenOncePerLine()
    {
        // Replace mode: '{}' gets replaced with each input line, one invocation per line.
        var (result, _) = Run("@('x','y') | Invoke-BashXargs -I '{}' echo prefix-'{}'-suffix");
        var joined = JoinBashText(result);
        Assert.Contains("prefix-x-suffix", joined);
        Assert.Contains("prefix-y-suffix", joined);
    }

    [Fact]
    public void Xargs_NullDelim_SplitsOnNul()
    {
        // -0: NUL-separated items in a single pipeline string.
        var (result, _) = Run("\"a`0b`0c\" | Invoke-BashXargs -0 -n 1 echo");
        var joined = JoinBashText(result);
        Assert.Contains("a", joined);
        Assert.Contains("b", joined);
        Assert.Contains("c", joined);
    }

    [Fact]
    public void Xargs_NullDelimWithReplace_RunsOncePerNulItem()
    {
        // -0 picks the delimiter even with -I: items split on NUL, not on lines.
        var (result, _) = Run("\"a b`0c`0\" | Invoke-BashXargs -0 -I '{}' echo 'f:{}'");
        var lines = JoinBashText(result).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[] { "f:a b", "f:c" }, lines);
    }

    [Fact]
    public void Xargs_NoRunIfEmpty_DoesNotInvokeCommandWhenInputIsEmpty()
    {
        // -r: with no input items, the command must not run. We probe by
        // wrapping a command that, if invoked, would emit a sentinel.
        var (result, _) = Run("@() | Invoke-BashXargs -r echo SHOULD-NOT-APPEAR");
        var joined = JoinBashText(result);
        Assert.DoesNotContain("SHOULD-NOT-APPEAR", joined);
    }

    [Fact]
    public void Xargs_TraceFlag_EchoesCommandToStderr()
    {
        // -t: the command line goes to stderr before each invocation — the error stream, not
        // Console.Error (which `2>/dev/null` / `2>&1` could not reach), and never stdout.
        var r = CmdResult.Run(_fixture.AcquireFresh(), "'hello' | Invoke-BashXargs -t echo");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(new[] { "hello" }, r.Lines.Select(l => l.TrimEnd('\n')).ToArray());
        Assert.Contains("echo hello", r.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Xargs_DashL1_RunsCommandPerLine()
    {
        // -L 1 batches one item per invocation (same shape as -n 1 here
        // since the oracle already segmented input by line).
        var (result, _) = Run("@('one','two') | Invoke-BashXargs -L 1 echo");
        var joined = JoinBashText(result);
        Assert.Contains("one", joined);
        Assert.Contains("two", joined);
    }

    [Fact]
    public void Xargs_LargeInput_HandlesAllItems()
    {
        // >100 items routed through xargs with -n 1.
        var (result, _) = Run("1..120 | Invoke-BashXargs -n 1 echo");
        var joined = JoinBashText(result);
        Assert.Contains("1", joined);
        Assert.Contains("60", joined);
        Assert.Contains("120", joined);
    }

    [Fact]
    public void Xargs_MultiTokenCommand_PassesLeadingArgsFirst()
    {
        // The leading args after the command name are passed before the
        // items appended from stdin. echo prefix item-from-stdin.
        var (result, _) = Run("'tail' | Invoke-BashXargs echo HEADER");
        var joined = JoinBashText(result);
        Assert.Contains("HEADER tail", joined);
    }

    [Fact]
    public void Xargs_NoCommand_EmitsMissingCommandError()
    {
        // Superseded by GNU parity: bare `xargs` runs the default command
        // `echo`, it does NOT error. Kept as a named regression that the old
        // error path is gone (see Xargs_NoCommand_DefaultsToEcho).
        var (result, errors) = Run("'x' | Invoke-BashXargs; $LASTEXITCODE");
        Assert.Empty(errors);
        Assert.Equal("0", result[^1]?.ToString());
    }

    [Fact]
    public void Xargs_ViaAlias_StillResolves()
    {
        // The Set-Alias xargs line in psm1 still binds to the cmdlet.
        var (result, _) = Run("'aliased' | xargs echo");
        var joined = JoinBashText(result);
        Assert.Contains("aliased", joined);
    }

    [Fact]
    public void Xargs_HelpFlag_EmitsUsageText()
    {
        var (result, _) = Run("Invoke-BashXargs --help");
        Assert.NotEmpty(result);
        var joined = string.Join("\n", result.Select(o => o?.ToString() ?? ""));
        Assert.Contains("xargs", joined, System.StringComparison.OrdinalIgnoreCase);
    }

    // ---- Directive 12: injection probes ----

    [Fact]
    public void Xargs_SubstitutionValueWithScriptBlockChars_IsTreatedLiterally()
    {
        // The input item contains $(throw "pwn"). If the cmdlet built a
        // script body by string concatenation with the substituted
        // command, this throw would fire and crash. Instead, the value
        // must travel through $args as a positional literal.
        var (result, _) = Run("'$(throw \"pwn\")' | Invoke-BashXargs -I '{}' echo '{}'");
        var joined = JoinBashText(result);
        // The literal "pwn" payload string must appear (no eval).
        Assert.Contains("throw", joined);
        Assert.Contains("pwn", joined);
    }

    [Fact]
    public void Xargs_InputItemWithSemicolon_DoesNotChainExtraCommands()
    {
        // Item is `echo;rm`. If the cmdlet concatenated the substitution
        // into a script body, two statements would run. Instead the
        // literal `echo;rm` must arrive as a single positional argument.
        var (result, _) = Run("'echo;rm' | Invoke-BashXargs -I '{}' echo prefix-'{}'-suffix");
        var joined = JoinBashText(result);
        Assert.Contains("prefix-echo;rm-suffix", joined);
    }

    // ---- R23b: GNU parity gaps ----
    // Oracle: GNU xargs (coreutils 9.x). Every case below was verified against
    // `bash -c` via WSL; the differential suite freezes the same scripts.

    [Fact]
    public void Xargs_NoCommand_DefaultsToEcho()
    {
        // GNU: `printf 'a b c\n' | xargs` runs the default command `echo`,
        // so the items are echoed space-joined. The old "no command
        // specified" error diverges from GNU.
        var (result, _) = Run("'a b c' | Invoke-BashXargs; $LASTEXITCODE");
        // Last emitted object is the exit code string.
        Assert.Equal("0", result[^1]?.ToString());
        Assert.Contains("a b c", JoinBashText(result));
    }

    [Fact]
    public void Xargs_DashI_SplitsOnWholeLinesNotWhitespace()
    {
        // GNU -I reads WHOLE LINES: `printf 'a b\nc d\n' | xargs -I{} echo
        // '[{}]'` prints `[a b]` then `[c d]`. The old tokenizer reused the
        // whitespace split even in -I mode, yielding four invocations.
        var (result, _) = Run("\"a b`nc d\" | Invoke-BashXargs -I '{}' echo '[{}]'");
        var joined = JoinBashText(result);
        Assert.Contains("[a b]", joined);
        Assert.Contains("[c d]", joined);
        Assert.DoesNotContain("[a]", joined);
    }

    [Fact]
    public void Xargs_DashLowerI_DefaultsReplaceTokenToBraces()
    {
        // GNU `-i` (no VALUE) is `-I` with the default replace string `{}`.
        // It takes NO separate value token: `xargs -i echo '[{}]'` runs echo
        // once per line. Route it through Arguments (emitter force-quotes it)
        // so the binder cannot swallow the following token.
        var (result, _) = Run("\"a b`nc\" | Invoke-BashXargs '-i' echo '[{}]'; $LASTEXITCODE");
        Assert.Equal("0", result[^1]?.ToString());
        Assert.Contains("[a b]", JoinBashText(result));
        Assert.Contains("[c]", JoinBashText(result));
    }

    [Fact]
    public void Xargs_DashLowerIAttached_ReadsReplaceStringFromTail()
    {
        // GNU `-i{}` is the attached form of `-i` (default `{}`); `-iX`
        // replaces the literal `X`.
        var (result, _) = Run("\"a b\" | Invoke-BashXargs '-iX' echo '[X]'; $LASTEXITCODE");
        Assert.Equal("0", result[^1]?.ToString());
        Assert.Contains("[a b]", JoinBashText(result));
    }

    [Fact]
    public void Xargs_DashLowerI_Bare_DoesNotCrashTheBinder()
    {
        // Regression: `-i` bare used to raise "Missing an argument for
        // parameter 'I'" because the declared string parameter consumed the
        // next token (or nothing). It must behave as `-I {}`.
        var (result, errors) = Run("'x' | Invoke-BashXargs '-i'; $LASTEXITCODE");
        Assert.Empty(errors);
        Assert.Equal("0", result[^1]?.ToString());
    }

    [Fact]
    public void Xargs_DefaultInput_DoubleQuotedTokenStaysOneItem()
    {
        // GNU default tokenizer honors quotes: `a "b c" d` splits into
        // a, b c, d. The old splitter dropped the quotes and split on the
        // space inside them.
        var (result, _) = Run("'a \"b c\" d' | Invoke-BashXargs echo; $LASTEXITCODE");
        Assert.Contains("a b c d", JoinBashText(result));
    }

    [Fact]
    public void Xargs_DefaultInput_BackslashEscapedSpaceStaysOneItem()
    {
        // GNU: `a\ b` is one item `a b`.
        var (result, _) = Run("'a\\ b' | Invoke-BashXargs echo; $LASTEXITCODE");
        Assert.Contains("a b", JoinBashText(result));
    }

    // Oracle (findutils 4.10): the items before the bad quote run, the quoted one does not, status 1.
    // REGRESSION: `it's` ran the command on `its` with status 0.
    [Theory]
    [InlineData("a \"b", "echo", "a", "double")]
    [InlineData("a it's c", "echo", "a", "single")]
    [InlineData("it's", "echo", "", "single")]
    [InlineData("it's", "-I '{}' echo '{}'", "", "single")]
    [InlineData("a b it's", "-n 1 echo", "a b", "single")]
    public void Xargs_UnmatchedQuote_IsAnError(string input, string args, string ran, string kind)
    {
        var (result, errors) = Run($"'{input.Replace("'", "''")}' | Invoke-BashXargs {args}; [string]$LASTEXITCODE");
        Assert.Equal((ran + " 1").Trim(), string.Join(' ', JoinBashText(result).Split('\n', System.StringSplitOptions.RemoveEmptyEntries)));
        Assert.Contains($"unmatched {kind} quote", Assert.Single(errors).ToString());
    }

    // REGRESSION: xargs took its reader's stop for a command that cannot run: an error record, and nothing after the
    // pipeline ran.
    [Theory]
    [InlineData("Invoke-BashXargs -n 1 echo")]
    [InlineData("Invoke-BashXargs -I '{}' echo '{}'")]
    public void Xargs_StoppedByItsReader_IsNoError(string xargs)
    {
        var (r, errs) = Run($"'1','2','3' | {xargs} | Select-Object -First 1; 'after'");
        Assert.Equal("1\nafter", JoinBashText(r).Replace("\n\n", "\n"));
        Assert.Empty(errs);
    }

    [Fact]
    public void Xargs_ExitCode_InvocationFailure_Is123()
    {
        // GNU: any invocation exiting 1..125 makes xargs exit 123.
        var exit = RunAndReadExitCode(
            "Invoke-BashXargs -n 1 Invoke-BashAwk 'BEGIN{exit 3}' 2>$null; $LASTEXITCODE");
        Assert.Equal(123, exit);
    }

    [Fact]
    public void Xargs_ExitCode_InvocationExit255_Is124()
    {
        // GNU: an invocation exiting 255 makes xargs exit 124.
        var exit = RunAndReadExitCode(
            "Invoke-BashXargs -n 1 Invoke-BashAwk 'BEGIN{exit 255}' 2>$null; $LASTEXITCODE");
        Assert.Equal(124, exit);
    }

    [Fact]
    public void Xargs_ExitCode_CommandNotFound_Is127()
    {
        // GNU: command cannot be found -> 127 and "No such file or directory".
        var exit = RunAndReadExitCode(
            "Invoke-BashXargs -n 1 no-such-command-xyz 2>$null; $LASTEXITCODE");
        Assert.Equal(127, exit);
    }

    [Fact]
    public void Xargs_ExitCode_AllInvocationsSucceed_Is0()
    {
        var exit = RunAndReadExitCode(
            "Invoke-BashXargs -n 1 Invoke-BashAwk 'BEGIN{}'; $LASTEXITCODE");
        Assert.Equal(0, exit);
    }

    [Fact]
    public void Xargs_ExitCode_InvocationExit126_Is123()
    {
        // GNU: exit status 126 from the invocation is treated like any other
        // 1..125 failure -> xargs exits 123 (126 is reserved for xargs itself
        // failing to run the command).
        var exit = RunAndReadExitCode(
            "Invoke-BashXargs -n 1 Invoke-BashAwk 'BEGIN{exit 126}' 2>$null; $LASTEXITCODE");
        Assert.Equal(123, exit);
    }

    [Fact]
    public void Xargs_ExitCode_InvocationExit125_Is123()
    {
        var exit = RunAndReadExitCode(
            "Invoke-BashXargs -n 1 Invoke-BashAwk 'BEGIN{exit 125}' 2>$null; $LASTEXITCODE");
        Assert.Equal(123, exit);
    }

    [Fact]
    public void Xargs_FlagsAfterTheCommand_BelongToTheCommand()
    {
        // GNU (wsl bash): `echo f | xargs grep -il foo` prints the matching file.
        // xargs options end at the command name; the old loop kept scanning and
        // took grep's `-il` as xargs `-i` with replace string `l`, so grep ran
        // with no file operand and printed nothing.
        // Forward slashes: xargs' default tokenizer treats `\` as an escape (GNU),
        // so a backslash path would be mangled before grep ever saw it.
        var file = Path.Combine(Path.GetTempPath(), "psbash-xargs-il-" + Guid.NewGuid().ToString("N") + ".txt")
            .Replace('\\', '/');
        File.WriteAllText(file, "foo\n");
        try
        {
            var (result, _) = Run($"'{file}' | Invoke-BashXargs grep '-il' FOO; $LASTEXITCODE");
            Assert.Equal("0", result[^1]?.ToString());
            Assert.Contains(Path.GetFileName(file), JoinBashText(result));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Xargs_DashI_KeepsTrailingBlanksAndStripsQuotes()
    {
        // GNU (wsl bash): -I strips LEADING blanks only and still processes
        // quotes and backslashes: `  a b  ` -> `[a b  ]`, `"x y" z` -> `[x y z]`,
        // `back\ slash` -> `[back slash]`.
        var (result, _) = Run(
            "\"  a b  `n`\"x y`\" z`nback\\ slash\" | Invoke-BashXargs -I '{}' echo '[{}]'");
        var joined = JoinBashText(result);
        Assert.Contains("[a b  ]", joined);
        Assert.Contains("[x y z]", joined);
        Assert.Contains("[back slash]", joined);
    }

    [Fact]
    public void Xargs_InvocationExit255_AbortsRemainingInvocations()
    {
        // GNU: a child exiting 255 makes xargs stop at once ("exited with status
        // 255; aborting") and exit 124; later items never run.
        var (result, _) = Run(
            "function t255 { Write-Output \"run $($args[0])\"; $global:LASTEXITCODE = 255 }; " +
            "@('1','2','3') | Invoke-BashXargs -n 1 t255 2>$null; $LASTEXITCODE");
        var joined = JoinBashText(result);
        Assert.Contains("run 1", joined);
        Assert.DoesNotContain("run 2", joined);
        Assert.Equal("124", result[^1]?.ToString());
    }

    [Fact]
    public void Xargs_Exit255AfterAnEarlierFailure_Is124()
    {
        // GNU (wsl bash): an earlier 1..125 failure (123) does not win over a
        // later 255 abort; xargs exits 124.
        var exit = RunAndReadExitCode(
            "function tmix { $global:LASTEXITCODE = if ($args[0] -eq '1') { 3 } else { 255 } }; " +
            "@('1','2') | Invoke-BashXargs -n 1 tmix 2>$null; $LASTEXITCODE");
        Assert.Equal(124, exit);
    }

    [Fact]
    public void Xargs_CommandNotFound_ReportsOnceAndStops()
    {
        // GNU (wsl bash): with two items, `xargs -n1 nosuchcmd` reports the miss
        // ONCE and exits 127 — it stops instead of retrying per item. Compare with
        // the one-item run rather than counting records: WriteBashError emits each
        // message on two channels.
        var (one, oneErrors) = Run(
            "@('1') | Invoke-BashXargs -n 1 no-such-command-xyz; $LASTEXITCODE");
        var (two, twoErrors) = Run(
            "@('1','2') | Invoke-BashXargs -n 1 no-such-command-xyz; $LASTEXITCODE");
        Assert.Equal("127", one[^1]?.ToString());
        Assert.Equal("127", two[^1]?.ToString());
        Assert.Equal(oneErrors.Count, twoErrors.Count);
    }

    [Fact]
    public void Xargs_DashL1_UnfinishedLineWithBadQuote_IsDropped()
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(), "@(\"a\", \"b 'bad\") | Invoke-BashXargs -L 1 echo RUN");
        Assert.Equal(1, r.ExitCode);
        Assert.Equal(new[] { "RUN a" }, r.Lines.Select(l => l.TrimEnd('\n')).ToArray());
        Assert.Contains("unmatched single quote", r.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Xargs_ReplaceMode_BackslashNewline_JoinsLinesWithNewline()
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(), "\"a\\`nb`na\\\\`nc\" | Invoke-BashXargs -I '{}' echo '[{}]'");
        Assert.Equal(0, r.ExitCode);
        var joined = string.Join("\n", r.Lines.Select(l => l.TrimEnd('\n')));
        Assert.Contains("[a\nb]", joined);
        Assert.Contains("[a\\]", joined);
        Assert.Contains("[c]", joined);
    }

    [Fact]
    public void Xargs_ReplaceMode_QuotedEmptyLine_RunsWithEmptyValue()
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(), "@('   ', \"''\", '\"\"') | Invoke-BashXargs -I '{}' echo '[{}]'");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(new[] { "[]", "[]" }, r.Lines.Select(l => l.TrimEnd('\n')).ToArray());
    }

    [Fact]
    public void Xargs_BadQuoteAfterChildAbort255_StillReportsQuoteErrorAndExits124()
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            "function t255q { $global:LASTEXITCODE = 255 }; @('a', \"'bad\") | Invoke-BashXargs -n 1 t255q");
        Assert.Equal(124, r.ExitCode);
        Assert.Contains("unmatched single quote", r.Stderr, StringComparison.Ordinal);
    }

    private int RunAndReadExitCode(string script)
    {
        var (result, _) = Run(script);
        var last = result.Count > 0 ? result[^1]?.ToString() : null;
        Assert.True(int.TryParse(last, out var code), $"expected exit code, got '{last}'");
        return code;
    }
}
