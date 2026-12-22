using System.Collections.Concurrent;
using PsBash.Host.Runtime;
using PsBash.Testing;
using Xunit;

namespace PsBash.Host.Tests.Runtime;

/// <summary>
/// A spare worker is never opened, for whoever comes next, with the home or temporary folder of the command that runs now
/// (<see cref="HostFolders"/>). The workers here record what they were opened with; HostRobustnessTests has the real host.
///
/// Oracle note (qa-rubric Directive 1): the pool has no bash equivalent.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class HostFoldersTests : IDisposable
{
    private static readonly string Home = OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME";
    private static readonly string Temp = OperatingSystem.IsWindows() ? "TEMP" : "TMPDIR";

    private readonly ProcessEnv _env = ProcessEnv.Preserve("USERPROFILE", "HOME", "TMP", "TEMP", "TMPDIR",
        "XDG_CACHE_HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME").Change(Home, "own-home").Change(Temp, "own-temp");

    public HostFoldersTests() => HostFolders.Keep();

    public void Dispose()
    {
        HostFolders.Forget();
        _env.Dispose();
    }

    private sealed class Worker : IAsyncDisposable
    {
        public readonly string OpenedWith = Now();
        public bool Disposed;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private static string Now() => Environment.GetEnvironmentVariable(Home) + " " + Environment.GetEnvironmentVariable(Temp);

    public static TheoryData<string> Folders => new() { "home", "temp" };

    private void CallerSets(string which) => _env.Change(which == "home" ? Home : Temp, "callers");

    [Theory, MemberData(nameof(Folders))]
    public async Task WhileACommandHasItsOwnFolder_NoSpareOpens_AndAfterItSparesHaveTheHosts(string which)
    {
        await using var pool = new WorkerPool<Worker>(warmTarget: 1, max: 2, static () => new Worker());
        await pool.WhenFirstWarm.WaitAsync(HangGuard.Limit);
        for (var i = 0; i < 4; i++)
        {
            CallerSets(which);
            var worker = await pool.AcquireAsync().WaitAsync(HangGuard.Limit); // tops the spares up
            Assert.True(i == 0 || worker.OpenedWith == "own-home own-temp", $"call {i + 1} got a worker opened with '{worker.OpenedWith}'");
            HostFolders.Restore();
            pool.Release(worker);
            Assert.True(HangGuard.SpinUntil(() => !pool.IsWarming), "the spare never opened");
        }
        Assert.Equal("own-home own-temp", Now());
    }

    [Theory]
    [InlineData("home", false)]
    [InlineData("home", true)] // the command is over again before the spare is open
    [InlineData("temp", false)]
    [InlineData("temp", true)]
    public async Task ASpareThatWasOpening_WhenACommandSetItsFolder_IsThrownAway(string which, bool commandEnds)
    {
        var opened = new ConcurrentQueue<Worker>();
        using var opening = new SemaphoreSlim(0);
        using var go = new SemaphoreSlim(0);
        await using var pool = new WorkerPool<Worker>(warmTarget: 1, max: 2, () =>
        {
            opening.Release();
            Assert.True(go.Wait(HangGuard.Limit), "never let go");
            var worker = new Worker();
            opened.Enqueue(worker);
            return worker;
        });
        Assert.True(await opening.WaitAsync(HangGuard.Limit)); // the first spare is half open
        CallerSets(which);
        if (commandEnds) HostFolders.Restore();
        go.Release(100);
        Assert.True(HangGuard.SpinUntil(() => opened.TryPeek(out var first) && first.Disposed), "the half-open spare was kept");
        Assert.True(HangGuard.SpinUntil(() => pool.IsReady), "the host never became ready");
        HostFolders.Restore();

        var next = await pool.AcquireAsync().WaitAsync(HangGuard.Limit);
        Assert.NotSame(opened.First(), next);
        Assert.Equal("own-home own-temp", next.OpenedWith);
        pool.Release(next);
    }

    [Fact]
    public void AStatefulSession_KeepsWhatItsUserSet()
    {
        HostFolders.Forget(); // such a host never calls Keep
        CallerSets("home");
        HostFolders.Restore();
        Assert.True(HostFolders.InPlace);
        Assert.Equal("callers own-temp", Now());
    }
}
