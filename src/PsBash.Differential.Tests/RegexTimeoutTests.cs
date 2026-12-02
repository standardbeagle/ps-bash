using PsBash.Testing;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A regex match that runs out of the host's match budget (<c>PSBASH_REGEX_TIMEOUT_SECS</c>) is a fatal error of the
/// command that ran it, worded as awk words it (<c>TOOL: regular expression match timed out</c>) with the tool's trouble
/// status: grep 2, expr 2, sed 4, find 1. REGRESSION: grep printed .NET's "The Regex engine has timed out ..." and
/// exited 0. Hand-written expectations: GNU's automata never time out, so bash has no output to compare with; the
/// statuses are the ones each GNU tool documents for a fatal error.
/// </summary>
public class RegexTimeoutTests
{
    // 40 a's then a non-match: exponential for a backtracking engine.
    private const string Setup = "x=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa; ";

    private static async Task<SpawnResult> RunAsync(string script)
    {
        // A host of its own, so the short budget below is the one it reads at start.
        var runner = PsBashRunner.Create().WithTimeout(90).WithEnv(new Dictionary<string, string>
        {
            ["PSBASH_PER_INVOCATION"] = "1",
            ["PSBASH_REGEX_TIMEOUT_SECS"] = "0.3",
        });
        Skip.If(runner.TryResolveBinary() is null, "ps-bash binary not found -- build PsBash.Shell first");
        return await runner.RunScriptAsync(Setup + script);
    }

    private static string Out(SpawnResult r) => r.Stdout.Replace("\r\n", "\n");

    [SkippableTheory]
    [InlineData("echo \"${x}!\" | grep -E '^(a+)+$'; echo \"rc=$?\"", "grep", 2)]
    [InlineData("echo \"${x}!\" | grep '^\\(a\\{1,\\}\\)\\{1,\\}$'; echo \"rc=$?\"", "grep", 2)]
    [InlineData("echo \"${x}!\" | sed -E 's/^(a+)+$/y/'; echo \"rc=$?\"", "sed", 4)]
    [InlineData("expr \"${x}!\" : '\\(aa*\\)*$'; echo \"rc=$?\"", "expr", 2)]
    public async Task Match_TimedOut_IsTheToolsErrorAndStatus(string script, string tool, int status)
    {
        var r = await RunAsync(script);
        Assert.Contains($"{tool}: regular expression match timed out", r.Stderr);
        Assert.DoesNotContain("Regex engine", r.Stderr + r.Stdout);
        Assert.EndsWith($"rc={status}\n", Out(r));
    }

    [SkippableFact]
    public async Task Grep_FileOperand_TimedOut_IsStatus2NotAReadError()
    {
        var r = await RunAsync("d=$(mktemp -d); echo \"${x}!\" > \"$d/f\"; grep -E '^(a+)+$' \"$d/f\"; echo \"rc=$?\"; rm -rf \"$d\"");
        Assert.Contains("grep: regular expression match timed out", r.Stderr);
        Assert.DoesNotContain("Regex engine", r.Stderr);
        Assert.EndsWith("rc=2\n", Out(r));
    }

    [SkippableFact]
    public async Task Find_Regex_TimedOut_IsStatus1()
    {
        var r = await RunAsync("d=$(mktemp -d); touch \"$d/${x}!\"; find \"$d\" -regextype posix-extended -regex '.*/(a+)+$'; echo \"rc=$?\"; rm -rf \"$d\"");
        Assert.Contains("find: regular expression match timed out", r.Stderr);
        Assert.EndsWith("rc=1\n", Out(r));
    }
}
