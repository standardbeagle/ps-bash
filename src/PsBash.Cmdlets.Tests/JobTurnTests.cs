using System.Diagnostics;
using System.Management.Automation.Runspaces;
using PsBash.Testing;
using Xunit;
using JobTurn = PsBash.Cmdlets.BashJobRunspaces.JobTurn;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Jobs launched from one runspace have their turn to begin, and make their first writes, in launch order
/// (<see cref="JobTurn"/>, docs/specs/background-jobs.md section 12.5). Oracle note (qa-rubric Directive 1): the ordering primitive is
/// ps-bash plumbing; the bash-visible order is pinned by the oils case "a &amp; b &amp;" (shell-grammar.spec.sh).
/// <para>Time is a <see cref="StepClock"/> the test moves by hand, and "still waiting" is read from the line's own count
/// of blocked waiters, so no verdict depends on how fast the machine is: a wait ends because a turn passed or because
/// the test stepped the clock past a deadline, never because real time ran out. One test occupies the whole thread
/// pool, so the class runs alone.</para>
/// </summary>
[Collection(ThreadPoolSaturationCollection.Name)]
public class JobTurnTests
{
    private static readonly Func<bool> NotStopping = static () => false;

    private static readonly TimeSpan NoGrace = TimeSpan.FromMinutes(5);

    /// <summary>Time for a launcher's lines, in Stopwatch ticks; moves only when the test steps it.</summary>
    private sealed class StepClock
    {
        private long _now = 1;
        public long Now() => Interlocked.Read(ref _now);
        public void Step(long ticks) => Interlocked.Add(ref _now, ticks);
        public void Step(TimeSpan by) => Step(Ticks(by));
        /// <summary>A span in Stopwatch ticks, rounded as JobTurn rounds its grace.</summary>
        public static long Ticks(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);
    }

    /// <summary><paramref name="wait"/> on its own thread; <c>Done</c> is set when it returns.</summary>
    private sealed class Waiter
    {
        public readonly ManualResetEventSlim Done = new();
        public Waiter(Action wait) => new Thread(() => { wait(); Done.Set(); }) { IsBackground = true }.Start();
    }

    /// <summary>Until a thread is blocked in <paramref name="line"/> (it looked, and its turn had not come).</summary>
    private static void UntilBlocked(Func<(int Waiting, long Checks)> line, Waiter w)
    {
        Assert.True(HangGuard.SpinUntil(() => line().Waiting > 0 || w.Done.IsSet), "the waiter never reached the line");
        Assert.False(w.Done.IsSet, "it did not wait at all");
    }

    /// <summary>
    /// After the clock stepped: until the waiter has looked again (and either returned or blocked again). Checks is read
    /// before Waiting: a waiter that woke has already left the wait when its check count moves.
    /// </summary>
    private static void UntilLookedAgain(Func<(int Waiting, long Checks)> line, Waiter w, long checksBefore)
        => Assert.True(HangGuard.SpinUntil(() => w.Done.IsSet || (line().Checks > checksBefore && line().Waiting > 0)),
            "the waiter never looked at the clock again");

    /// <summary><paramref name="act"/> returns without the clock moving: it did not wait for time.</summary>
    private static void ReturnsAtOnce(Action act, string what)
        => Assert.True(new Waiter(act).Done.Wait(HangGuard.Limit), what);

    [Fact]
    public void LaterJob_BeginsOnceTheEarlierOneHasBegun()
    {
        using var launcher = RunspaceFactory.CreateRunspace();
        var clock = new StepClock();
        var first = JobTurn.Next(launcher, NoGrace, clock.Now)!;
        var second = JobTurn.Next(launcher, NoGrace, clock.Now)!;
        var w = new Waiter(() => second.Enter(NotStopping));

        UntilBlocked(() => second.BeginLine, w);   // the clock is still, so only the first job's begin can free it
        first.Enter(NotStopping);
        Assert.True(w.Done.Wait(HangGuard.Limit), "the second job did not begin once the first had");
    }

    // The later a job was launched, the sooner it arrives here, each one before the next: only the wait puts them in order.
    // Without the wait in Enter the numbers are 4 3 2 1.
    [Fact]
    public void JobsThatArriveInReverse_HaveTheirTurnsInLaunchOrder()
    {
        using var launcher = RunspaceFactory.CreateRunspace();
        var clock = new StepClock();
        var turns = Enumerable.Range(0, 4).Select(_ => JobTurn.Next(launcher, NoGrace, clock.Now)!).ToArray();
        var waiters = new List<Waiter>();
        for (int i = turns.Length - 1; i > 0; i--)
        {
            var turn = turns[i];
            var w = new Waiter(() => turn.Enter(NotStopping));
            waiters.Add(w);
            Assert.True(HangGuard.SpinUntil(() => w.Done.IsSet || turn.BeginLine.Waiting == waiters.Count), "a job never reached the line");
        }
        var before = turns.Select(t => t.BeginOrder).ToArray();
        turns[0].Enter(NotStopping);
        foreach (var w in waiters) Assert.True(w.Done.Wait(HangGuard.Limit), "a job never had its turn");
        Assert.Equal([1L, 2, 3, 4], turns.Select(t => t.BeginOrder));
        Assert.Equal([0L, 0, 0, 0], before);
    }

    // REGRESSION (macOS runner): job 4's first statement read the time 0.33 ms before job 3's, and the test that compared
    // those times called it a wrong order. This is that moment, held still: Enter reads the clock once before its wait and
    // once after it let the next job go, and the second read does not return until the next job is through its own Enter.
    // So a body's first statement is not in launch order; the number the turn takes before it lets the next one go is.
    [Fact]
    public void TheNextJobMayGoBeforeEnterReturns_AndIsStillTheLaterTurn()
    {
        using var launcher = RunspaceFactory.CreateRunspace();
        JobTurn? first = null, second = null;
        int here = Environment.CurrentManagedThreadId, reads = 0;
        bool nextWentThrough = false;
        long Clock()
        {
            if (Environment.CurrentManagedThreadId == here && ++reads == 2)
                nextWentThrough = new Waiter(() => second!.Enter(NotStopping)).Done.Wait(HangGuard.Limit);
            return 1;
        }
        first = JobTurn.Next(launcher, NoGrace, Clock)!;
        second = JobTurn.Next(launcher, NoGrace, Clock)!;
        first.Enter(NotStopping);
        Assert.True(nextWentThrough, "the next job did not go while the first was still in Enter");
        Assert.Equal([1L, 2], [first.BeginOrder, second.BeginOrder]);
    }

    // REGRESSION (Windows fleet s22e): holding the next body until the earlier job's first write made a run of silent
    // jobs start one grace apart (the 3rd began 215 ms after its `&`). Bodies begin as soon as the earlier ones have:
    // with the clock still, a grace can never run out, so a begin that waited for one would never return.
    [Fact]
    public void SilentJobs_BeginWithoutWaitingForEachOthersWrites()
    {
        using var launcher = RunspaceFactory.CreateRunspace();
        var clock = new StepClock();
        var a = JobTurn.Next(launcher, NoGrace, clock.Now)!;
        var b = JobTurn.Next(launcher, NoGrace, clock.Now)!;
        var c = JobTurn.Next(launcher, NoGrace, clock.Now)!;
        ReturnsAtOnce(() => { a.Enter(NotStopping); b.Enter(NotStopping); c.Enter(NotStopping); },
            "three silent jobs could not begin without time passing");
        Assert.Equal(0, c.BeginLine.Waiting);
    }

    // REGRESSION (Windows fleet s22a, `echo word_a & echo word_b &` printed word_b first 1 of 3 runs): both bodies had
    // begun in order, then their first writes raced. A job's first write now waits for the earlier job's.
    [Fact]
    public void FirstWrite_WaitsUntilTheEarlierJobHasWritten()
    {
        using var launcher = RunspaceFactory.CreateRunspace();
        var clock = new StepClock();
        var first = JobTurn.Next(launcher, NoGrace, clock.Now)!;
        var second = JobTurn.Next(launcher, NoGrace, clock.Now)!;
        first.Enter(NotStopping);
        second.Enter(NotStopping);
        var w = new Waiter(() => second.WaitToWrite(NotStopping));

        UntilBlocked(() => second.WriteLine, w);
        first.Pass();
        Assert.True(w.Done.Wait(HangGuard.Limit), "the second job could not write once the first had");
    }

    // An earlier job that begins but neither writes, sleeps nor ends (a CPU loop, output to a file) holds the next
    // one's first write only for its grace: still held a tick before it, free at it (well inside the 2 s bounded wait).
    [Fact]
    public void SilentEarlierJob_HoldsTheNextWriteOnlyForItsGrace()
    {
        var grace = TimeSpan.FromMilliseconds(50);
        using var launcher = RunspaceFactory.CreateRunspace();
        var clock = new StepClock();
        var first = JobTurn.Next(launcher, grace, clock.Now)!;
        var second = JobTurn.Next(launcher, NoGrace, clock.Now)!;
        first.Enter(NotStopping);
        second.Enter(NotStopping);
        var w = new Waiter(() => second.WaitToWrite(NotStopping));
        UntilBlocked(() => second.WriteLine, w);

        var checks = second.WriteLine.Checks;
        clock.Step(StepClock.Ticks(grace) - 1);
        UntilLookedAgain(() => second.WriteLine, w, checks);
        Assert.False(w.Done.IsSet, "the write went before the earlier job's grace was up");

        clock.Step(1);
        Assert.True(w.Done.Wait(HangGuard.Limit), "the grace ran out and the write still waited");
        Assert.True(grace < JobTurn.MaxWait, "the grace must end the wait, not the bounded wait");
    }

    // REGRESSION (Windows fleet s22k, "the second job's write waited 2014 ms"): the grace was a Timer, whose callback runs
    // on the thread pool. With every pool thread busy (a loaded host, many jobs, parallel test classes) it did not run,
    // and a 50 ms grace held the next write for the whole 2 s bounded wait. The waiter now enforces the deadline itself:
    // with the pool full and the clock stepped only to the grace (not to the bounded wait), the write goes.
    [Fact]
    public void SilentEarlierJobsGrace_HoldsWithEveryPoolThreadBusy()
    {
        ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
        ThreadPool.GetMinThreads(out int minWorkers, out _);
        var release = new ManualResetEventSlim();   // not disposed: queued items may still be waking on it
        Assert.True(ThreadPool.SetMaxThreads(minWorkers, maxIo), "could not cap the thread pool");
        try
        {
            for (int i = 0; i < minWorkers * 2; i++) ThreadPool.UnsafeQueueUserWorkItem(static e => ((ManualResetEventSlim)e!).Wait(), release);
            HangGuard.SpinUntil(() => ThreadPool.PendingWorkItemCount > 0);
            Assert.True(ThreadPool.PendingWorkItemCount > 0, "the pool never filled up, so this test proves nothing");

            var grace = TimeSpan.FromMilliseconds(50);
            using var launcher = RunspaceFactory.CreateRunspace();
            var clock = new StepClock();
            var first = JobTurn.Next(launcher, grace, clock.Now)!;
            var second = JobTurn.Next(launcher, NoGrace, clock.Now)!;
            first.Enter(NotStopping);
            second.Enter(NotStopping);
            var w = new Waiter(() => second.WaitToWrite(NotStopping));
            UntilBlocked(() => second.WriteLine, w);

            clock.Step(grace);
            Assert.True(w.Done.Wait(HangGuard.Limit), "with the pool busy the grace did not free the second job's write");
            Assert.True(ThreadPool.PendingWorkItemCount > 0, "the pool drained during the test, so it proves nothing");
        }
        finally
        {
            release.Set();
            ThreadPool.SetMaxThreads(maxWorkers, maxIo);
        }
    }

    // A job's sleep passes its turn: in bash the next job would already be writing. The clock never moves, so only the
    // pass can free the write.
    [Fact]
    public void EarlierJobThatSleeps_LetsTheNextWrite()
    {
        using var launcher = RunspaceFactory.CreateRunspace();
        var stepClock = new StepClock();
        var first = JobTurn.Next(launcher, NoGrace, stepClock.Now)!;
        var second = JobTurn.Next(launcher, NoGrace, stepClock.Now)!;
        var clock = JobClock.Launch();
        clock.Turn = first;
        first.Enter(NotStopping);
        second.Enter(NotStopping);
        clock.Blocking();
        ReturnsAtOnce(() => second.WaitToWrite(NotStopping), "the earlier job's sleep did not let the next one write");
    }

    [Fact]
    public void EarlierJobsThatEndedOutOfOrder_DoNotHoldUpTheNext()
    {
        using var launcher = RunspaceFactory.CreateRunspace();
        var clock = new StepClock();
        var a = JobTurn.Next(launcher, JobTurn.DefaultGrace, clock.Now)!;
        var b = JobTurn.Next(launcher, JobTurn.DefaultGrace, clock.Now)!;
        var c = JobTurn.Next(launcher, JobTurn.DefaultGrace, clock.Now)!;
        b.Pass();
        a.Pass();
        ReturnsAtOnce(() => c.Enter(NotStopping), "jobs that ended out of order still held up the next");
    }

    // A job whose start was refused never begins: the next waits the bounded wait (still waiting a tick before it, free
    // at it), and after that the abandoned job holds up nobody.
    [Fact]
    public void AnEarlierJobThatNeverBegins_HoldsTheNextOnlyForTheBoundedWait()
    {
        using var launcher = RunspaceFactory.CreateRunspace();
        var clock = new StepClock();
        _ = JobTurn.Next(launcher, JobTurn.DefaultGrace, clock.Now)!; // refused start: never enters, never ends
        var second = JobTurn.Next(launcher, JobTurn.DefaultGrace, clock.Now)!;
        var third = JobTurn.Next(launcher, JobTurn.DefaultGrace, clock.Now)!;

        var w = new Waiter(() => second.Enter(NotStopping));
        UntilBlocked(() => second.BeginLine, w);
        var checks = second.BeginLine.Checks;
        var oneMs = StepClock.Ticks(TimeSpan.FromMilliseconds(1));
        clock.Step(StepClock.Ticks(JobTurn.MaxWait) - oneMs);
        UntilLookedAgain(() => second.BeginLine, w, checks);
        Assert.False(w.Done.IsSet, "the second job gave up on the first before the bounded wait was up");
        clock.Step(oneMs);
        Assert.True(w.Done.Wait(HangGuard.Limit), "the bounded wait ran out and the second job still waited");

        ReturnsAtOnce(() => third.Enter(NotStopping), "the third job waited for the abandoned first");
    }

    [Fact]
    public void AStoppedJob_StopsWaiting()
    {
        using var launcher = RunspaceFactory.CreateRunspace();
        var clock = new StepClock();
        _ = JobTurn.Next(launcher, JobTurn.DefaultGrace, clock.Now)!;
        var second = JobTurn.Next(launcher, JobTurn.DefaultGrace, clock.Now)!;
        ReturnsAtOnce(() => second.Enter(static () => true), "a stopped job kept waiting for its turn");
    }

    [Fact]
    public void JobsOfDifferentRunspaces_DoNotWaitForEachOther()
    {
        using var one = RunspaceFactory.CreateRunspace();
        using var other = RunspaceFactory.CreateRunspace();
        var clock = new StepClock();
        _ = JobTurn.Next(one, JobTurn.DefaultGrace, clock.Now)!;
        var elsewhere = JobTurn.Next(other, JobTurn.DefaultGrace, clock.Now)!;
        ReturnsAtOnce(() => elsewhere.Enter(NotStopping), "a job waited for one launched from another runspace");
    }
}
