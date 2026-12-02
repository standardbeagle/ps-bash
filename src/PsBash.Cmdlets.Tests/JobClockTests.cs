using System.Diagnostics;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// A background job's sleeps count from its launch (<see cref="JobClock"/>, docs/specs/background-jobs.md section
/// 12.5). Oracle note (qa-rubric Directive 1): the clock is ps-bash plumbing for a start lag bash does not have; the
/// bash-visible result is pinned by the oils cases "wait for N parallel jobs and check failure" and "wait -n"
/// (background.spec.sh).
/// </summary>
public class JobClockTests
{
    private static long Ms(long ms) => ms * Stopwatch.Frequency / 1000;

    [Fact]
    public void Sleep_LongerThanTheStartLag_SleepsOnlyTheRest()
    {
        var clock = new JobClock(0);
        clock.Begin(Ms(15));
        Assert.Equal(15, clock.Settle(30, Ms(15)));
        Assert.Equal(0, clock.DebtMs);
    }

    [Fact]
    public void StartLag_LongerThanTheSleep_CarriesToTheNextSleep()
    {
        var clock = new JobClock(0);
        clock.Begin(Ms(25));
        Assert.Equal(0, clock.Settle(10, Ms(25)));
        Assert.Equal(15, clock.DebtMs);
        Assert.Equal(15, clock.Settle(30, Ms(26)));
        Assert.Equal(0, clock.DebtMs);
        Assert.Equal(40, clock.Settle(40, Ms(60)));
    }

    [Fact]
    public void TimeTheBodySpends_IsNotDebt()
    {
        // The body began 5 ms late and then worked 100 ms before sleeping: only the 5 ms is paid back.
        var clock = new JobClock(0);
        clock.Begin(Ms(5));
        Assert.Equal(45, clock.Settle(50, Ms(105)));
    }

    [Fact]
    public void JobThatStartedOnTime_SleepsInFull()
    {
        var clock = new JobClock(Ms(100));
        clock.Begin(Ms(100));
        Assert.Equal(20, clock.Settle(20, Ms(100)));
    }

    [Fact]
    public void Begin_OnlyTheFirstCallCounts()
    {
        var clock = new JobClock(0);
        clock.Begin(Ms(10));
        clock.Begin(Ms(500));
        Assert.Equal(10, clock.DebtMs);
    }

    [Fact]
    public void BodyThatNeverBegan_MeasuresTheLagAtItsFirstSleep()
    {
        var clock = new JobClock(0);
        Assert.Equal(-1, clock.DebtMs);
        Assert.Equal(12, clock.Settle(20, Ms(8)));
    }

    [Fact]
    public void ClockBehindTheLaunch_OwesNothing()
    {
        var clock = new JobClock(Ms(50));
        clock.Begin(Ms(40));
        Assert.Equal(0, clock.DebtMs);
        Assert.Equal(20, clock.Settle(20, Ms(40)));
    }

    [Fact]
    public void HugeSleep_IsNotSettled()
    {
        var clock = new JobClock(0);
        clock.Begin(Ms(30));
        var huge = long.MaxValue / 2;
        Assert.Equal(huge, clock.Settle(huge, Ms(30)));
    }

    [Theory]
    [InlineData(30, 10, 20, 0)]
    [InlineData(10, 30, 0, 20)]
    [InlineData(10, 10, 0, 0)]
    [InlineData(10, 0, 10, 0)]
    public void Pay_SleepsTheExcessAndKeepsTheRestOwed(long requested, long debt, long sleep, long left)
    {
        Assert.Equal((sleep, left), JobClock.Pay(requested, debt));
    }
}

/// <summary>
/// <c>Invoke-BashSleep</c> in a job whose body began late sleeps only what is left of D after the start lag; outside a
/// job it sleeps D in full. Checked on the delay the sleep asks for (<see cref="InvokeBashSleepCommand.Sleeping"/>), not
/// on how long it took, so the verdict does not depend on how busy the machine is.
/// </summary>
public class JobClockSleepTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public JobClockSleepTests(SharedPwshFixture fixture) => _fixture = fixture;

    /// <summary>Runs <paramref name="script"/> and returns every delay a sleep in <paramref name="pwsh"/>'s runspace asked for.</summary>
    private static List<long> SleepsOf(System.Management.Automation.PowerShell pwsh, string script)
    {
        var asked = new List<long>();
        void Record(System.Management.Automation.Runspaces.Runspace? rs, long ms)
        {
            if (ReferenceEquals(rs, pwsh.Runspace)) lock (asked) asked.Add(ms);
        }
        InvokeBashSleepCommand.Sleeping += Record;
        try { CmdResult.Run(pwsh, script).AssertSuccess(); }
        finally { InvokeBashSleepCommand.Sleeping -= Record; }
        lock (asked) return [.. asked];
    }

    [Fact]
    public void JobThatStartedLate_SleepEndsAtLaunchPlusTheDuration()
    {
        var pwsh = _fixture.AcquireFresh();
        // Launched at 0, body began at 3 s: `sleep 4` owes 3 s of start lag and sleeps the 1 s left, so it ends 4 s
        // after the launch, not 7.
        var clock = new JobClock(0);
        clock.Begin(3000 * Stopwatch.Frequency / 1000);
        pwsh.Runspace.SessionStateProxy.SetVariable(JobClock.VariableName, clock);
        try
        {
            Assert.Equal([1000L], SleepsOf(pwsh, "Invoke-BashSleep 4"));
            Assert.Equal(0, clock.DebtMs);
        }
        finally
        {
            pwsh.Runspace.SessionStateProxy.PSVariable.Remove(JobClock.VariableName);
        }
    }

    [Fact]
    public void OutsideAJob_SleepsInFull()
    {
        var pwsh = _fixture.AcquireFresh();
        Assert.Equal([100L], SleepsOf(pwsh, "Invoke-BashSleep 0.1"));
    }
}
