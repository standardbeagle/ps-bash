using PsBash.Testing;
using Xunit;

namespace PsBash.Shell.Tests.Pty;

/// <summary>
/// With <c>PSBASH_PTY=1</c> the launcher returns once its shell has ended, and passes on everything the shell wrote.
/// REGRESSION: it held the slave of its own terminal open and waited without a limit for the output to end, so it never
/// returned after <c>exit</c>. The orders of these steps: <c>models/races/launcher-exit.kdl</c>.
/// </summary>
[Trait("Platform", "Posix")]
public class LauncherExitPtyTests
{
    private static string Launcher()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX-only");
        var launcher = PtyHarness.FindPsBashBinary();
        Skip.If(launcher is null, "ps-bash binary not found — build src/PsBash.Shell first");
        return launcher!;
    }

    [SkippableFact]
    public async Task AfterExit_TheLauncherReturnsWithTheShellsStatus()
    {
        await using var shell = await PtyHarness.StartAsync(Launcher(),
            environment: new Dictionary<string, string> { ["PSBASH_PTY"] = "1" });

        await shell.WriteKeysAsync("echo \"pty=$PSBASH_PTY_ATTACHED\"\r");
        await shell.WaitForRegexAsync("pty=1"); // the launcher's own terminal, not the plain way
        await shell.WriteKeysAsync("exit 3\r");

        Assert.Equal(3, await shell.WaitForExitAsync(HangGuard.Limit));
    }

    [SkippableFact]
    public async Task TheLastOutput_IsPassedOnBeforeTheLauncherReturns()
    {
        await using var shell = await StartWithHostAsync("""
            i=0; while [ $i -lt 500 ]; do echo "line $i of the output"; i=$((i+1)); done
            echo last words; exit 5
            """, ready: "line 0 of", lastOutputSecs: HangGuard.Seconds); // a slow machine is no reason to lose any of it

        Assert.Equal(5, await shell.WaitForExitAsync(HangGuard.Limit));
        Assert.Contains("line 499 of the output\nlast words", await shell.WaitForRegexAsync("last words"));
    }

    [SkippableFact]
    public async Task AProgramLeftBehindOnTheTerminal_DoesNotKeepTheLauncher()
    {
        // It ignores the hang-up, keeps the terminal, and ends when told to (or by itself after ten minutes).
        await using var shell = await StartWithHostAsync("""
            trap '' HUP
            ( i=0; while [ ! -e "$HOME/over" ] && [ $i -lt 6000 ]; do sleep 0.1; i=$((i+1)); done; : > "$HOME/ended" ) &
            echo last words; exit 4
            """, ready: "last words");

        var ended = Path.Combine(shell.TempHome, "ended");
        try
        {
            Assert.Equal(4, await shell.WaitForExitAsync(HangGuard.Limit));
            Assert.False(File.Exists(ended), "the program was to outlive the launcher");
        }
        finally { File.WriteAllText(Path.Combine(shell.TempHome, "over"), ""); }
        Assert.True(HangGuard.SpinUntil(() => File.Exists(ended)), "the program did not live until it was told to end");
    }

    /// <summary>The launcher with a shell script in the host's place.</summary>
    private static async Task<PtyHarness> StartWithHostAsync(string script, string ready, int lastOutputSecs = 2)
    {
        var launcher = Launcher();
        var host = Path.Combine(Path.GetTempPath(), "psh-host-" + Guid.NewGuid().ToString("N")[..12]);
        const string OnlyOnItsTerminal = "[ \"$PSBASH_PTY_ATTACHED\" = 1 ] || exit 99\n";
        File.WriteAllText(host, "#!/bin/sh\n" + OnlyOnItsTerminal + script.ReplaceLineEndings("\n") + "\n");
#pragma warning disable CA1416 // Launcher() skips on Windows
        File.SetUnixFileMode(host, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
        try
        {
            return await PtyHarness.StartAsync(launcher, readyPattern: ready,
                environment: new Dictionary<string, string>
                {
                    ["PSBASH_PTY"] = "1", ["PSBASH_HOST"] = host,
                    ["PSBASH_PTY_LAST_OUTPUT_SECS"] = lastOutputSecs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }
        finally { File.Delete(host); }
    }
}
