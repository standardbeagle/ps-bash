using System.Diagnostics;
using System.Management.Automation;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <c>ps</c> names each process's user from the per-id cache (<see cref="PsBash.Core.Platform.AccountNames"/>,
/// libc <c>getpwuid_r</c>) instead of a <c>getent passwd UID</c> child per process, and the current user from
/// <c>geteuid</c> instead of an <c>id -un</c> child. Oracle: procps <c>ps -eo pid=,ruser:64=</c> (the real uid's name,
/// which is the <c>Uid:</c> field ps-bash reads) and <c>id -un</c>.
/// REGRESSION: <c>ps -e</c> over ~270 processes took 2.2 s on WSL, ~8 ms of <c>getent</c> spawn per process.
/// </summary>
[Collection(WallClockBoundCollection.Name)] // its per-entry guard is a wall-clock bound: measured alone, not beside the parallel classes
public class PsNativeUserTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public PsNativeUserTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
    }

    private List<PSObject> Ps(string args)
    {
        var pwsh = _fixture.AcquireFresh();
        var r = pwsh.AddScript($"Invoke-BashPs {args}").Invoke();
        pwsh.Commands.Clear();
        return r.Where(o => o?.TypeNames.Contains("PsBash.PsEntry") == true).ToList();
    }

    [Fact]
    public void EveryProcessUser_MatchesProcps()
    {
        if (!OperatingSystem.IsLinux()) return;
        string procps;
        try { procps = StatNativeOracleTests.Tool("ps", "-eo", "pid=,ruser:64="); }
        catch { return; } // no procps on this runner
        var oracle = procps.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length == 2)
            .ToDictionary(p => int.Parse(p[0]), p => p[1].Trim());
        int compared = 0;
        foreach (var e in Ps("-e"))
        {
            int pid = Convert.ToInt32(e.Properties["PID"].Value);
            // A process that started or ended between the two listings is not comparable.
            if (!oracle.TryGetValue(pid, out var user)) continue;
            Assert.Equal(user, (string)e.Properties["User"].Value);
            compared++;
        }
        Assert.True(compared > 0, "no process was listed by both");
    }

    [Fact]
    public void DefaultListing_IsTheCurrentUsersProcesses()
    {
        if (OperatingSystem.IsWindows()) return;
        var me = StatNativeOracleTests.Tool("id", "-un").Trim();
        Assert.Equal(me, PsBash.Core.Platform.AccountNames.CurrentUserName());
        foreach (var e in Ps("-f"))
            Assert.Equal(me, (string)e.Properties["User"].Value);
    }

    [Fact]
    public void ListingEveryProcess_DoesNotSpawnAProcessEach()
    {
        // The per-process `getent` child cost 7-8 ms a process on WSL (beagle-ab); without it a Debug build lists a
        // process in ~1.7 ms there (its /proc reads plus building and formatting the entry). The bound sits between
        // the two: a guard against the per-process child, not a benchmark.
        if (!OperatingSystem.IsLinux()) return;
        Ps("-e"); // warm
        var sw = Stopwatch.StartNew();
        var all = Ps("aux");
        sw.Stop();
        Assert.NotEmpty(all);
        var perProcessMs = sw.Elapsed.TotalMilliseconds / all.Count;
        Assert.True(perProcessMs < 4.0,
            $"ps aux took {sw.Elapsed.TotalMilliseconds:F0} ms for {all.Count} processes ({perProcessMs:F2} ms each) — a per-process child is back?");
    }
}
