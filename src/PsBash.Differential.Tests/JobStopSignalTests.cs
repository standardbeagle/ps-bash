using PsBash.Testing;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// <c>kill -STOP</c>/<c>-TSTP</c>/<c>-TTIN</c>/<c>-TTOU</c> on a background job stops it and <c>kill -CONT</c> /
/// <c>bg</c> / <c>fg</c> resume it; none of them ends it (docs/specs/background-jobs.md §11). REGRESSION: the stop family
/// ended the job, and <c>wait</c> gave 147/148. Oracle (bash 5.2.21): <c>sleep 5 &amp; kill -STOP $!; kill -CONT $!;
/// kill $!; wait $!</c> is 143, and the job is in state T while stopped. Hand-written: bash without job control prints
/// <c>jobs</c> as Running even while stopped (it never asks for stop reports), and pids differ; ps-bash shows Stopped,
/// as bash with <c>set -m</c> does. A job in the shell's own process cannot be frozen: kill says so and the job runs on.
/// </summary>
public class JobStopSignalTests
{
    private static async Task<SpawnResult> RunAsync(string script, bool processJobs = true)
    {
        var runner = PsBashRunner.Create().WithTimeout(90);
        Skip.If(runner.TryResolveBinary() is null, "ps-bash binary not found -- build PsBash.Shell first");
        return await runner.RunScriptAsync((processJobs ? "export PSBASH_BG_MODE=process\n" : "") + script);
    }

    private static string Out(SpawnResult r) => r.Stdout.Replace("\r\n", "\n");

    [SkippableTheory]
    [InlineData("STOP")]
    [InlineData("TSTP")]
    [InlineData("TTIN")]
    [InlineData("TTOU")]
    public async Task ProcessJob_StopThenCont_IsStoppedNotEnded(string sig)
    {
        var r = await RunAsync(
            $"sleep 30 & p=$!; kill -{sig} $p; echo \"stop=$?\"; jobs; kill -0 $p && echo alive; " +
            "kill -CONT $p; echo \"cont=$?\"; jobs; kill $p; wait $p; echo \"wait=$?\"");
        var lines = Out(r).Split('\n');
        Assert.Equal("stop=0", lines[0]);
        Assert.Contains("Stopped", lines[1]);
        Assert.Equal("alive", lines[2]);
        Assert.Equal("cont=0", lines[3]);
        Assert.Contains("Running", lines[4]);
        Assert.Equal("wait=143", lines[5]);
    }

    [SkippableFact]
    public async Task ProcessJob_Stop_FreezesItsProcess_OnLinux()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "reads the job's state from /proc");
        var r = await RunAsync(
            "sleep 30 & p=$!; sleep 31 & q=$!; kill -STOP $p; echo \"p=$(cut -d' ' -f3 /proc/$p/stat) q=$(cut -d' ' -f3 /proc/$q/stat)\"; " +
            "kill -CONT $p; echo \"p=$(cut -d' ' -f3 /proc/$p/stat) q=$(cut -d' ' -f3 /proc/$q/stat)\"; kill -9 $p $q; wait $p; echo \"wait=$?\"");
        // A process that is not stopped sleeps or runs from one moment to the next (S, R; D while it reads a page), so only
        // T can be required, or ruled out. REGRESSION: the test wanted S after CONT and failed when it saw R.
        // The second job shows that the signal reached the named job and no other.
        Assert.Matches(@"\Ap=T q=[SRD]\np=[SRD] q=[SRD]\nwait=137\n\z", Out(r));
    }

    [SkippableFact]
    public async Task ProcessJob_Bg_ResumesAStoppedJob_AndFgWaitsForIt()
    {
        var r = await RunAsync(
            "{ sleep 1; echo done; } & p=$!; kill -STOP $p; bg; echo \"bg=$?\"; jobs; wait $p; echo \"wait=$?\"; " +
            "{ sleep 1; exit 4; } & kill -STOP $!; fg >/dev/null; echo \"fg=$?\"");
        var o = Out(r);
        Assert.StartsWith("[1]+ ", o);
        Assert.Contains("&\nbg=0\n", o);
        Assert.Contains("Running", o);
        Assert.EndsWith("done\nwait=0\nfg=4\n", o);
    }

    [SkippableFact]
    public async Task InProcessJob_Stop_IsReportedUnsupported_AndTheJobRunsOn()
    {
        var r = await RunAsync(
            "export PSBASH_BG_MODE=inproc; sleep 30 & p=$!; kill -STOP $p; echo \"stop=$?\"; " +
            "kill -0 $p && echo alive; kill -CONT $p; echo \"cont=$?\"; kill $p; wait $p; echo \"wait=$?\"",
            processJobs: false);
        Assert.Equal("stop=1\nalive\ncont=0\nwait=143\n", Out(r));
        Assert.Contains("Operation not supported", r.Stderr);
    }

    // Oracle (bash 5.2.21): `trap 'echo trapped; exit 3' USR2; echo start; kill -USR2 $$` prints start then trapped,
    // status 3. REGRESSION: a trap that ended with `exit` lost its own output.
    [SkippableTheory]
    [InlineData("kill -USR2 $$")]
    [InlineData("sh -c \"kill -USR2 $$\"")]   // another shell sends it: the statement-boundary poll runs the trap
    public async Task Trap_EndingWithExit_KeepsItsOutput(string send)
    {
        var r = await RunAsync($"trap 'echo trapped; exit 3' USR2; echo start; {send}; echo after", processJobs: false);
        Assert.Equal("start\ntrapped\n", Out(r));
        Assert.Equal(3, r.ExitCode);
    }
}
