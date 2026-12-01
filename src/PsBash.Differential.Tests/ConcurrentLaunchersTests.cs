using System.Diagnostics;
using PsBash.Testing;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// Real concurrent launchers against one session's hosts (docs/specs/executor-slots.md): more simultaneous commands than
/// fit on slot 0 must spill to other slots, run in parallel, and keep their shell state apart. Hand-written asserts: the
/// oracle fixture runs one script at a time.
/// </summary>
public class ConcurrentLaunchersTests
{
    private const int Launchers = 4; // more than slot 0 can run at once, fewer than MaxExecSlots (6): no private-host fallback, bounded memory
    private const int HoldSeconds = 2;

    [SkippableFact]
    public async Task ManyLaunchers_RunInParallel_AndKeepTheirStateApart()
    {
        // The suite default is a private host per launcher; this test is about the shared daemon and its slots, so it
        // runs its own session (own endpoint) whose hosts exit by themselves a few seconds after the last command.
        var env = new Dictionary<string, string>
        {
            ["PSBASH_PER_INVOCATION"] = "0",
            ["PSBASH_SESSION"] = "slots" + Guid.NewGuid().ToString("N")[..8],
            ["PSBASH_HOST_IDLE_SECS"] = "15",
        };
        var runner = PsBashRunner.Create().WithEnv(env);
        Skip.If(runner.TryResolveBinary() is null, "ps-bash binary not found -- build PsBash.Shell first");

        // First burst creates the slot daemons (a cold runspace each); only the second, warm burst is timed.
        await Task.WhenAll(Enumerable.Range(0, Launchers).Select(i => runner.RunScriptAsync($"sleep {HoldSeconds}; echo warm{i}")));

        // Overlap is proven by a BARRIER, not by a stopwatch: each launcher checks in (a file) and then waits until all
        // of them have. Run serially, the first would wait for check-ins that can only come after it ends, so the barrier
        // never completes (the script gives up at the hang guard and prints how many it saw). Every launcher seeing all
        // of them means all were running at once, however fast or loaded the box is.
        var barrier = Directory.CreateTempSubdirectory("psbash-launchers-").FullName.Replace('\\', '/');
        int polls = (int)(HangGuard.Limit.TotalSeconds / 0.05);
        try
        {
            var runs = Enumerable.Range(0, Launchers).Select(i =>
                runner.RunScriptAsync(
                    $"v=launcher{i}; d='{barrier}'; : > \"$d/$v\"; n=0; " +
                    $"while [ \"$(ls \"$d\" | wc -l)\" -lt {Launchers} ] && [ $n -lt {polls} ]; do sleep 0.05; n=$((n+1)); done; " +
                    "echo \"$(ls \"$d\" | wc -l) $v\"")).ToArray();
            var results = await Task.WhenAll(runs);

            for (int i = 0; i < Launchers; i++)
            {
                Assert.Equal(0, results[i].ExitCode);
                var fields = results[i].Stdout.Trim().Split(' ');
                Assert.Equal($"launcher{i}", fields[^1]);   // each kept its own shell state
                Assert.True(int.Parse(fields[0].Trim(), System.Globalization.CultureInfo.InvariantCulture) == Launchers,
                    $"launcher{i} saw {fields[0]} of {Launchers} launchers running: they did not overlap");
            }
        }
        finally { try { Directory.Delete(barrier, recursive: true); } catch { /* best effort */ } }
    }
}
