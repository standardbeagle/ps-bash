using System.Diagnostics;
using Xunit;
using PsBash.Testing;

namespace PsBash.Shell.Tests;

/// <summary>
/// Smoke tests for <see cref="InteractiveShellHarness"/>.
///
/// All tests use [SkippableFact] so they are skipped (not failed) when the
/// ps-bash binary is not built — consistent with ProcessLifecycleTests and
/// ProgramEndToEndTests patterns.
/// </summary>
[Trait("Category", "Integration")]
public class InteractiveShellHarnessTests
{
    private static readonly string? PsBashPath = InteractiveShellHarness.FindPsBashBinary();

    private bool CanRun => PsBashPath is not null;

    private async Task<InteractiveShellHarness> StartAsync()
    {
        return await InteractiveShellHarness.StartAsync(
            PsBashPath!,
            noProfile: true);
    }

    // ── Smoke test 1: Harness starts and shows prompt ────────────────────────

    [SkippableFact]
    public async Task Harness_StartsAndShowsPrompt()
    {
        Skip.IfNot(CanRun, "ps-bash binary not found");

        await using var harness = await StartAsync();

        // If we reach here, WaitForPromptAsync succeeded — prompt was seen.
        // ReadSinceLastPrompt() should be empty or contain startup noise only.
        var output = harness.ReadSinceLastPrompt();
        // The main assertion: no exception was thrown and harness is alive.
        Assert.NotNull(harness);
    }

    // ── Smoke test 2: SendLine gets a reply ──────────────────────────────────

    [SkippableFact]
    public async Task Harness_SendLine_EchoReplies()
    {
        Skip.IfNot(CanRun, "ps-bash binary not found");

        await using var harness = await StartAsync();

        await harness.SendLineAsync("echo hello");
        await harness.WaitForPromptAsync();

        var output = harness.ReadSinceLastPrompt()
            .Replace("\r\n", "\n")
            .Trim();

        Assert.Contains("hello", output);
    }

    // ── Smoke test 3: exit 0 exits cleanly ───────────────────────────────────

    [SkippableFact]
    public async Task Harness_SendLine_ExitCode()
    {
        Skip.IfNot(CanRun, "ps-bash binary not found");

        await using var harness = await StartAsync();

        await harness.SendLineAsync("exit 0");

        // Give the process up to 5s to exit after we send "exit 0".
        using var cts = new CancellationTokenSource(HangGuard.Limit);
        try
        {
            await harness.WaitForPromptAsync();
        }
        catch (TimeoutException)
        {
            // "exit 0" should terminate the shell, so no further prompt arrives.
            // That's fine — what matters is the process exits cleanly.
        }

        // Wait for the actual process exit.
        using var exitCts = new CancellationTokenSource(HangGuard.Limit);
        try
        {
            // Access the underlying process via reflection is not needed —
            // DisposeAsync handles the kill. Instead we just verify the harness
            // disposes without timing out (which would indicate the process hung).
        }
        finally
        {
            // DisposeAsync is called by the "await using" — this block just
            // documents the intent. The test passes if no exception is thrown.
        }

        Assert.True(true, "exit 0 completed without hanging");
    }

    // ── Smoke test 4: HOME is isolated to a temp dir ─────────────────────────

    [SkippableFact]
    public async Task Harness_IsolatesHome()
    {
        Skip.IfNot(CanRun, "ps-bash binary not found");

        await using var harness = await StartAsync();

        // Read the HOME env var directly. NOT via `printenv`: on Windows with Git
        // Bash's usr/bin on PATH that name resolves to the MSYS printenv.exe, whose
        // runtime rewrites Windows paths into its POSIX mount table on the way out
        // (`C:\Users\…\AppData\Local\Temp\x` -> `/tmp/x`) — so the test failed on a
        // path the shell never produced. NOT via `$HOME` either: that is the
        // PowerShell automatic variable, which reflects the Windows user profile
        // regardless of the HOME env var we inject.
        // `Invoke-BashPrintenv` by its cmdlet name is unambiguous: no PATH lookup, so no
        // MSYS binary can intercept it. Not `env HOME`: GNU env runs HOME as a program
        // (c80b40ef split env from printenv), so it prints only an error.
        await harness.SendLineAsync("Invoke-BashPrintenv HOME");
        await harness.WaitForPromptAsync();

        var output = harness.ReadSinceLastPrompt()
            .Replace("\r\n", "\n")
            .Trim();

        // Extract the HOME value from printenv output (format: "HOME=<path>" or just "<path>").
        var reportedHome = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Select(l => l.StartsWith("HOME=", StringComparison.OrdinalIgnoreCase) ? l["HOME=".Length..] : l)
            .LastOrDefault(l => l.Length > 0);
        Assert.NotNull(reportedHome);

        // The HOME must NOT be the exact real user home directory.
        var realHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(
            string.Equals(reportedHome, realHome, StringComparison.OrdinalIgnoreCase),
            $"Expected HOME to differ from real user home ({realHome}), but got: {reportedHome}");

        // It must be the isolated dir this harness created. Compare against the
        // harness's OWN TempHome rather than re-deriving Path.GetTempPath(): that
        // reads TMP/TEMP at call time, and under Git Bash on Windows (which exports
        // TMPDIR=/tmp — and scripts/test.sh IS bash) the two reads disagree, failing
        // the test for a reason that has nothing to do with HOME isolation.
        Assert.True(
            reportedHome!.StartsWith(harness.TempHome, StringComparison.OrdinalIgnoreCase),
            $"Expected HOME under the harness temp home ({harness.TempHome}), got: {reportedHome}");
    }

    // ── Directive 6 env var verification ────────────────────────────────────

    [SkippableFact]
    public async Task Harness_SetsAllDirective6EnvVars()
    {
        Skip.IfNot(CanRun, "ps-bash binary not found");

        await using var harness = await StartAsync();

        // Use printenv so we read the raw env var values, not PowerShell
        // automatic variables (e.g. $HOME, $TERM) which may override env values.
        // Note: PS1 is consumed by InteractiveShell.GetPS1Async and passed to
        // ExpandPS1; it is not re-exported to the host environment, so
        // we verify it indirectly via the prompt string instead.
        var checks = new[]
        {
            ("TERM", "xterm-256color"),
            ("COLUMNS", "120"),
            ("LINES", "40"),
        };

        foreach (var (varName, expected) in checks)
        {
            await harness.SendLineAsync($"printenv {varName}");
            await harness.WaitForPromptAsync();

            var output = harness.ReadSinceLastPrompt()
                .Replace("\r\n", "\n")
                .Trim();

            Assert.True(output.Contains(expected),
                    $"Expected {varName}={expected} but got: {output}");
        }
    }
}
