using System.Collections.ObjectModel;
using System.Management.Automation;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>Runs a script and counts the children it started through <see cref="ChildStdio.Start"/>.</summary>
internal static class SpawnProbe
{
    public static (int Children, Collection<PSObject> Output) Run(PowerShell pwsh, string script)
    {
        using var spawns = ChildSpawnCount.Watch(pwsh.Runspace);
        var output = pwsh.AddScript(script).Invoke();
        pwsh.Commands.Clear();
        return (spawns.Count, output);
    }
}

/// <summary>
/// The counter the per-entry guards (<c>stat</c>, <c>ls</c>, <c>find -ls</c>, <c>ps</c>, the same-file check) rely
/// on: it must see a child started from a runspace's pipeline and from a direct call, and only in its own scope.
/// A guard that counts zero because the counter is blind would pass forever.
/// </summary>
public class ChildSpawnCountTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public ChildSpawnCountTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
    }

    private static string Program => OperatingSystem.IsWindows() ? "cmd.exe" : "true";
    private static string[] Args => OperatingSystem.IsWindows() ? new[] { "/c", "exit 0" } : Array.Empty<string>();

    [Fact]
    public void CountsTheChildrenAPipelineStarts()
    {
        var pwsh = _fixture.AcquireFresh();
        var args = string.Join(",", Args.Select(a => "'" + a + "'"));
        var (children, _) = SpawnProbe.Run(pwsh,
            $"1..3 | ForEach-Object {{ [PsBash.Cmdlets.BashRuntime]::RunChildProcess('{Program}', [string[]]@({args}), [TimeSpan]::FromSeconds({PsBash.Testing.HangGuard.Limit.TotalSeconds})) }} | Out-Null");
        Assert.Equal(3, children);
    }

    [Fact]
    public void CountsTheChildrenThisFlowStarts_AndNothingAfterTheScope()
    {
        int counted;
        using (var spawns = ChildSpawnCount.WatchThisFlow())
        {
            BashRuntime.RunChildProcess(Program, Args, PsBash.Testing.HangGuard.Limit);
            BashRuntime.RunChildProcess(Program, Args, PsBash.Testing.HangGuard.Limit);
            counted = spawns.Count;
        }
        Assert.Equal(2, counted);

        using var other = ChildSpawnCount.WatchThisFlow();
        Assert.Equal(0, other.Count);
    }

    [Fact]
    public void ARunspaceScope_DoesNotCountAnotherRunspacesChildren()
    {
        var pwsh = _fixture.AcquireFresh();
        using var mine = ChildSpawnCount.Watch(pwsh.Runspace);
        // A child started outside that runspace (this thread has no default runspace of its own).
        BashRuntime.RunChildProcess(Program, Args, PsBash.Testing.HangGuard.Limit);
        Assert.Equal(0, mine.Count);
    }
}
