using System.Runtime.InteropServices;
using Xunit;

namespace PsBash.Shell.Tests.Pty;

/// <summary>
/// Ctrl+C at a <c>ps-bash -i</c> prompt, under a real pseudo-terminal: the foreground command is interrupted, its
/// status is 130, and the prompt returns (bash). REGRESSION: the launcher (the process that waits for the
/// interactive host) installed no SIGINT handler, so the terminal's SIGINT killed it by default action; the parent
/// shell then took the terminal back and the orphaned host died with "worker connection lost" (TUI-EVAL #1).
/// </summary>
[Collection("PtyHarness")]
public class CtrlCPtyTests
{
    private static readonly TimeSpan Timeout = PsBash.Testing.HangGuard.Limit; // a hang guard only

    // A fresh prompt after <after>. The tty driver flushes unread input on SIGINT (as for
    // bash), so the next keys are typed only once the prompt is back.
    private static string PromptAfter(string after) => after + @"[\s\S]*?" + PtyHarness.PromptPattern;

    [SkippableTheory]
    [Trait("Platform", "Posix")]
    [InlineData("echo started; sleep 30")]
    [InlineData("echo started; while true; do :; done")]
    public async Task CtrlC_InterruptsTheForegroundCommand_AndTheShellLives(string command)
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            "POSIX-only — the ConPTY path is verified by the Windows ConPTY driver");
        var psBash = PtyHarness.FindPsBashBinary();
        Skip.If(psBash is null, "ps-bash launcher binary not found — build src/PsBash.Shell first");

        await using var harness = await PtyHarness.StartAsync(psBash!);

        await harness.WriteKeysAsync(command + "\n");
        await harness.WaitForRegexAsync(@"\nstarted\n", Timeout);

        await harness.WriteKeysAsync("\x03");
        await harness.WaitForRegexAsync(PromptAfter(@"\nstarted\n"), Timeout);
        await harness.WriteKeysAsync("echo after_rc=$?\n");
        var transcript = await harness.WaitForRegexAsync(@"after_rc=\d+\n", Timeout);

        Assert.DoesNotContain("worker connection lost", transcript);
        Assert.True(transcript.Contains("after_rc=130\n", StringComparison.Ordinal), "the command was not interrupted:\n" + transcript);

        // Still a working shell: a second command runs.
        await harness.WriteKeysAsync("echo still_alive\n");
        await harness.WaitForRegexAsync(@"\nstill_alive\n", Timeout);
    }

    /// <summary>
    /// Ctrl+C goes to the foreground command of the terminal it is typed in, and to nothing else: a job in the background
    /// there, and the foreground command of another terminal, run on.
    /// </summary>
    [SkippableFact]
    [Trait("Platform", "Posix")]
    public async Task CtrlC_ReachesOnlyTheForegroundCommandOfItsOwnTerminal()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            "POSIX-only — the ConPTY path is verified by the Windows ConPTY driver");
        var psBash = PtyHarness.FindPsBashBinary();
        Skip.If(psBash is null, "ps-bash launcher binary not found — build src/PsBash.Shell first");

        await using var other = await PtyHarness.StartAsync(psBash!);
        await using var typed = await PtyHarness.StartAsync(psBash!);
        var release = Path.Combine(other.TempHome, "release");
        await other.WriteKeysAsync($"echo started; until [ -e {release} ]; do sleep 0.1; done; echo other_rc=$?\n");
        await other.WaitForRegexAsync(@"\nstarted\n", Timeout);

        await typed.WriteKeysAsync("sleep 600 & job=$!\n");
        await typed.WaitForRegexAsync(PromptAfter(@"job=\$!"), Timeout);
        await typed.WriteKeysAsync("echo started; sleep 600\n");
        await typed.WaitForRegexAsync(@"\nstarted\n", Timeout);
        await typed.WriteKeysAsync("\x03");
        await typed.WaitForRegexAsync(PromptAfter(@"\nstarted\n"), Timeout);
        await typed.WriteKeysAsync("echo after_rc=$?; kill -0 $job && echo job_alive; kill $job\n");
        var transcript = await typed.WaitForRegexAsync(@"after_rc=\d+\n(?:job_alive\n)?[\s\S]*?" + PtyHarness.PromptPattern, Timeout);
        Assert.True(transcript.Contains("after_rc=130\njob_alive\n", StringComparison.Ordinal), transcript);

        await File.WriteAllTextAsync(release, "");
        await other.WaitForRegexAsync(@"\nother_rc=0\n", Timeout);
    }

    /// <summary>Ctrl+C at the prompt drops the half-typed line and keeps the shell (bash: a fresh prompt).</summary>
    [SkippableFact]
    [Trait("Platform", "Posix")]
    public async Task CtrlC_AtThePrompt_KeepsTheShell()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            "POSIX-only — the ConPTY path is verified by the Windows ConPTY driver");
        var psBash = PtyHarness.FindPsBashBinary();
        Skip.If(psBash is null, "ps-bash launcher binary not found — build src/PsBash.Shell first");

        await using var harness = await PtyHarness.StartAsync(psBash!);

        await harness.WriteKeysAsync("echo half_typed");
        await harness.WaitForRegexAsync("half_typed", Timeout);
        await harness.WriteKeysAsync("\x03");
        await harness.WaitForRegexAsync(PromptAfter(@"\^C"), Timeout);
        await harness.WriteKeysAsync("echo prompt_ok\n");
        var transcript = await harness.WaitForRegexAsync(@"\nprompt_ok\n", Timeout);

        Assert.DoesNotContain("worker connection lost", transcript);
        Assert.DoesNotContain("half_typedecho", transcript);
    }
}
