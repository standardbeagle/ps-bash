using PsBash.Testing;
using System.Text.RegularExpressions;
using PsBash.Host.Runtime;
using Xunit;

namespace PsBash.Host.Tests.Runtime;

/// <summary>
/// A command that cannot be stopped used to wedge the shared host: it held the host's execution lease
/// after its launcher left, so every later command hung (`grep -E '(a+)+$'` pegged a host for 26 min
/// while `echo alive` waited behind it). Two layers: a default regex match timeout prevents the common
/// cause; the stuck-command backstop poisons (exits) a host whose cancelled command never returns.
/// Serialized: the watchdog's Enabled/Grace/Terminate are process-wide seams.
/// </summary>
[Collection(nameof(StuckCommandTests))]
[CollectionDefinition(nameof(StuckCommandTests), DisableParallelization = true)]
public class StuckCommandTests : IDisposable
{
    private readonly bool _enabled = StuckCommandWatchdog.Enabled;
    private readonly TimeSpan _grace = StuckCommandWatchdog.Grace;
    private readonly Action<string> _terminate = StuckCommandWatchdog.Terminate;

    public void Dispose()
    {
        StuckCommandWatchdog.Enabled = _enabled;
        StuckCommandWatchdog.Grace = _grace;
        StuckCommandWatchdog.Terminate = _terminate;
    }

    [Fact]
    public async Task CancelledCommandThatNeverStops_PoisonsTheHost()
    {
        var poisoned = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        StuckCommandWatchdog.Enabled = true;
        StuckCommandWatchdog.Grace = TimeSpan.FromMilliseconds(100);
        StuckCommandWatchdog.Terminate = r => poisoned.TrySetResult(r);

        var never = new TaskCompletionSource<int>().Task;
        _ = StuckCommandWatchdog.OnCancelled(never, "command"); // never completes: the watchdog is what is under test

        var reason = await poisoned.Task.WaitAsync(HangGuard.Limit);
        Assert.Contains("did not stop within", reason);
        Assert.Contains("execution lease", reason);
    }

    [Fact]
    public async Task CancelledCommandThatStops_DoesNotPoison()
    {
        bool poisoned = false;
        StuckCommandWatchdog.Enabled = true;
        // A grace the hang guard's size: the command stops at once, so a preempted test thread can never make the
        // stop look late (a 300 ms grace could run out between OnCancelled and SetResult on a loaded box).
        StuckCommandWatchdog.Grace = HangGuard.Limit;
        StuckCommandWatchdog.Terminate = _ => poisoned = true;

        var stops = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = StuckCommandWatchdog.OnCancelled(stops.Task, "command");
        stops.SetResult(130);                 // the command honoured Stop
        await watch.WaitAsync(HangGuard.Limit); // the watchdog's own decision, not a sleep
        Assert.False(poisoned);
    }

    [Fact]
    public void Disabled_NeverPoisons()
    {
        bool poisoned = false;
        StuckCommandWatchdog.Enabled = false;
        StuckCommandWatchdog.Grace = TimeSpan.Zero;
        StuckCommandWatchdog.Terminate = _ => poisoned = true;
        StuckCommandWatchdog.OnCancelled(new TaskCompletionSource<int>().Task, "command");
        Assert.False(poisoned);
    }

    [Theory]
    [InlineData(null, 15.0)]
    [InlineData("5", 5.0)]
    [InlineData("2.5", 2.5)]
    [InlineData("garbage", 15.0)]
    [InlineData("-1", 15.0)]
    public void RegexTimeout_Resolve(string? env, double expectedSecs)
        => Assert.Equal(TimeSpan.FromSeconds(expectedSecs), HostRegexTimeout.Resolve(env));

    [Fact]
    public void RegexTimeout_ZeroDisables() => Assert.Null(HostRegexTimeout.Resolve("0"));

    [Theory]
    [InlineData("600", 0L, 600L * 1024 * 1024)]
    [InlineData("0", 8L << 30, 0L)]                 // explicit 0 disables
    [InlineData(null, 8L << 30, 2L << 30)]          // default: a quarter of what is available, capped at 2 GB
    [InlineData("garbage", 8L << 30, 2L << 30)]
    [InlineData(null, 32L << 30, 2L << 30)]         // big machine: capped at 2 GB
    [InlineData(null, 4L << 30, 1L << 30)]
    public void MemoryLimit_Resolve(string? env, long available, long expected)
        => Assert.Equal(expected, HostMemoryGuard.ResolveLimit(env, available));

    [Fact]
    public void MemoryGuard_OverLimit_CancelsTheCommandOnce()
    {
        var priorLimit = HostMemoryGuard.LimitBytes;
        var priorRead = HostMemoryGuard.ReadUsage;
        try
        {
            HostMemoryGuard.LimitBytes = 1000;
            long usage = 10;
            HostMemoryGuard.ReadUsage = () => usage;
            HostMemoryGuard.ReadLive = () => usage;             // everything is live: the verdict agrees with the cheap look
            using var cts = new CancellationTokenSource();
            using var guard = HostMemoryGuard.Watch(cts);

            guard.Check();
            Assert.False(guard.Breached);
            Assert.False(cts.IsCancellationRequested);

            usage = 5000;
            guard.Check();
            Assert.True(guard.Breached);
            Assert.True(cts.IsCancellationRequested);
            Assert.Contains("memory limit", guard.Message);
        }
        finally
        {
            HostMemoryGuard.LimitBytes = priorLimit;
            HostMemoryGuard.ReadUsage = priorRead;
        }
    }

    [Fact]
    public void BusyTrim_RunsWhenACommandEndsFarAboveTheFloor_ThenOnlyAfterAsMuchMoreGrowth()
    {
        var priorCommitted = HostMemoryGuard.ReadCommitted;
        var priorTrim = HostMemoryGuard.Trim;
        var priorDelay = HostMemoryGuard.IdleTrimDelay;
        var priorLimit = HostMemoryGuard.LimitBytes;
        try
        {
            HostMemoryGuard.ResetIdleTrim();
            HostMemoryGuard.LimitBytes = 0;
            HostMemoryGuard.IdleTrimDelay = TimeSpan.FromHours(1);
            long committed = 200L << 20;
            int trims = 0;
            HostMemoryGuard.ReadCommitted = () => committed;
            HostMemoryGuard.Trim = () => { trims++; committed -= 100L << 20; };
            using (HostMemoryGuard.Watch(new CancellationTokenSource())) { }   // floor 200 MB

            // Back to back, never idle: 200 MB over the floor trims as the command ends, no timer.
            committed += 200L << 20;
            using (HostMemoryGuard.Watch(new CancellationTokenSource())) { }
            Assert.Equal(1, trims);
            Assert.False(HostMemoryGuard.TrimPending);

            // The trim left 300 MB, the new floor: 100 MB more is an idle trim's worth, not a busy one.
            committed += 100L << 20;
            using (HostMemoryGuard.Watch(new CancellationTokenSource())) { }
            Assert.Equal(1, trims);
            Assert.True(HostMemoryGuard.TrimPending);
        }
        finally
        {
            HostMemoryGuard.ReadCommitted = priorCommitted;
            HostMemoryGuard.Trim = priorTrim;
            HostMemoryGuard.IdleTrimDelay = priorDelay;
            HostMemoryGuard.LimitBytes = priorLimit;
            HostMemoryGuard.ResetIdleTrim();
        }
    }

    // An idle host gives back what a big command grew the heap to; a host running small commands never trims, and a
    // command that starts before the trim runs cancels it.
    [Theory]
    [InlineData(10L << 20, false)]   // grew 10 MB since the last trim: nothing to give back
    [InlineData(100L << 20, true)]   // grew 100 MB: trim once idle
    public void IdleTrim_RunsOnlyAfterTheHeapGrew_AndOnlyWhileIdle(long growth, bool expectTrim)
    {
        var priorCommitted = HostMemoryGuard.ReadCommitted;
        var priorTrim = HostMemoryGuard.Trim;
        var priorDelay = HostMemoryGuard.IdleTrimDelay;
        var priorLimit = HostMemoryGuard.LimitBytes;
        try
        {
            HostMemoryGuard.ResetIdleTrim();
            HostMemoryGuard.LimitBytes = 0;                         // no usage polling
            HostMemoryGuard.IdleTrimDelay = TimeSpan.FromHours(1);   // the test runs the trim itself
            long committed = 200L << 20;
            int trims = 0;
            HostMemoryGuard.ReadCommitted = () => committed;
            HostMemoryGuard.Trim = () => { trims++; committed = 150L << 20; };
            using (HostMemoryGuard.Watch(new CancellationTokenSource())) { }   // the first command sets the floor
            Assert.False(HostMemoryGuard.TrimPending);

            committed += growth;
            using (HostMemoryGuard.Watch(new CancellationTokenSource())) { }
            Assert.Equal(expectTrim, HostMemoryGuard.TrimPending);
            if (!expectTrim) return;

            // A command started since: the scheduled trim is stale and does nothing.
            long scheduledAt = HostMemoryGuard.Generation;
            using (HostMemoryGuard.Watch(new CancellationTokenSource()))
                HostMemoryGuard.IdleTrim(scheduledAt);
            Assert.Equal(0, trims);

            // Idle since the last command: trim once, and the trimmed size is the new floor.
            HostMemoryGuard.IdleTrim(HostMemoryGuard.Generation);
            Assert.Equal(1, trims);
            Assert.False(HostMemoryGuard.TrimPending);
            committed += 10L << 20;
            using (HostMemoryGuard.Watch(new CancellationTokenSource())) { }
            Assert.False(HostMemoryGuard.TrimPending);
        }
        finally
        {
            HostMemoryGuard.ReadCommitted = priorCommitted;
            HostMemoryGuard.Trim = priorTrim;
            HostMemoryGuard.IdleTrimDelay = priorDelay;
            HostMemoryGuard.LimitBytes = priorLimit;
            HostMemoryGuard.ResetIdleTrim();
        }
    }

    [Theory]
    [InlineData(500L, false)]   // reclaimed memory (garbage / committed-but-free pages) never kills a command
    [InlineData(5000L, true)]   // memory that survives a full collection is the command's: stop it
    public void MemoryGuard_OnlyCountsWhatSurvivesAReclaim(long usageAfterReclaim, bool expectBreach)
    {
        var priorLimit = HostMemoryGuard.LimitBytes;
        var priorRead = HostMemoryGuard.ReadUsage;
        var priorReclaim = HostMemoryGuard.Reclaim;
        var priorLive = HostMemoryGuard.ReadLive;
        try
        {
            HostMemoryGuard.LimitBytes = 1000;
            long live = 5000;                                   // working set is over the limit before the reclaim
            var reclaims = 0;
            HostMemoryGuard.ReadUsage = () => 5000;
            HostMemoryGuard.Reclaim = () => { reclaims++; live = usageAfterReclaim; };
            HostMemoryGuard.ReadLive = () => live;
            using var cts = new CancellationTokenSource();
            using var guard = HostMemoryGuard.Watch(cts);

            guard.Check();

            Assert.Equal(1, reclaims);
            Assert.Equal(expectBreach, guard.Breached);
            Assert.Equal(expectBreach, cts.IsCancellationRequested);
        }
        finally
        {
            HostMemoryGuard.LimitBytes = priorLimit;
            HostMemoryGuard.ReadUsage = priorRead;
            HostMemoryGuard.Reclaim = priorReclaim;
            HostMemoryGuard.ReadLive = priorLive;
        }
    }

    // A working set just over the limit with live memory just under it reclaimed on EVERY 500 ms poll: back-to-back
    // blocking GCs slowed `yes | sort` to a crawl, so it never reached the limit and never stopped.
    [Fact]
    public void MemoryGuard_AfterAClearReclaim_BacksOffUntilGrowthOrTime()
    {
        var priorLimit = HostMemoryGuard.LimitBytes;
        var priorRead = HostMemoryGuard.ReadUsage;
        var priorReclaim = HostMemoryGuard.Reclaim;
        var priorLive = HostMemoryGuard.ReadLive;
        var priorNow = HostMemoryGuard.Now;
        var priorBackoff = HostMemoryGuard.ReclaimBackoff;
        try
        {
            HostMemoryGuard.LimitBytes = 800;
            HostMemoryGuard.ReclaimBackoff = TimeSpan.FromSeconds(5);
            long usage = 900, clock = 0;
            var reclaims = 0;
            HostMemoryGuard.ReadUsage = () => usage;
            HostMemoryGuard.Reclaim = () => reclaims++;
            HostMemoryGuard.ReadLive = () => 700;               // live stays under the limit
            HostMemoryGuard.Now = () => clock;
            using var cts = new CancellationTokenSource();
            using var guard = HostMemoryGuard.Watch(cts);

            guard.Check();
            Assert.Equal(1, reclaims);
            clock += 500; guard.Check();                        // next poll, no real growth: no reclaim
            Assert.Equal(1, reclaims);
            usage = 900 + 800 / 8; guard.Check();               // grew by an eighth of the limit: reclaim
            Assert.Equal(2, reclaims);
            clock += 5000; guard.Check();                       // or enough time passed: reclaim
            Assert.Equal(3, reclaims);
            Assert.False(guard.Breached);
        }
        finally
        {
            HostMemoryGuard.LimitBytes = priorLimit;
            HostMemoryGuard.ReadUsage = priorRead;
            HostMemoryGuard.Reclaim = priorReclaim;
            HostMemoryGuard.ReadLive = priorLive;
            HostMemoryGuard.Now = priorNow;
            HostMemoryGuard.ReclaimBackoff = priorBackoff;
        }
    }

    [Fact]
    public void MemoryGuard_UnderLimit_DoesNotPayForAReclaim()
    {
        var priorLimit = HostMemoryGuard.LimitBytes;
        var priorRead = HostMemoryGuard.ReadUsage;
        var priorReclaim = HostMemoryGuard.Reclaim;
        try
        {
            HostMemoryGuard.LimitBytes = 1000;
            var reclaims = 0;
            HostMemoryGuard.ReadUsage = () => 10;
            HostMemoryGuard.Reclaim = () => reclaims++;
            using var cts = new CancellationTokenSource();
            using var guard = HostMemoryGuard.Watch(cts);

            guard.Check();

            Assert.Equal(0, reclaims);                          // the 500 ms poll must stay cheap
            Assert.False(guard.Breached);
        }
        finally
        {
            HostMemoryGuard.LimitBytes = priorLimit;
            HostMemoryGuard.ReadUsage = priorRead;
            HostMemoryGuard.Reclaim = priorReclaim;
        }
    }

    [Fact]
    public void CatastrophicPattern_WithTheHostTimeout_FailsInsteadOfRunningForever()
    {
        // The exact grep probe: exponential backtracking (2^40 steps, never finishes on any machine). With the host's
        // timeout applied it throws (the process-wide default is read once, so this pins an explicit instance): the
        // RegexMatchTimeoutException is the timeout's own report, so it is the proof; no elapsed-time check.
        var rx = new Regex("(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(500));
        Assert.Throws<RegexMatchTimeoutException>(() => rx.Match(new string('a', 40) + "!"));
    }
}
