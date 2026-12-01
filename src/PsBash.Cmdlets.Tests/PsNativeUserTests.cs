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

    /// <summary>The per-process <c>getent</c> child and the <c>id -un</c> child are gone: listing every process starts
    /// no child at all (the process count is the machine's, so the check is zero, not a count per process).</summary>
    [Theory]
    [InlineData("aux")]
    [InlineData("-e")]
    [InlineData("-ef")]
    [InlineData("")]
    public void ListingProcesses_StartsNoChild(string args)
    {
        if (!OperatingSystem.IsLinux()) return;
        var pwsh = _fixture.AcquireFresh();
        var (children, output) = SpawnProbe.Run(pwsh, $"Invoke-BashPs {args}");
        Assert.True(args == "" || output.Count > 0);
        Assert.True(children == 0, $"ps {args} over {output.Count} processes started {children} children");
    }
}
