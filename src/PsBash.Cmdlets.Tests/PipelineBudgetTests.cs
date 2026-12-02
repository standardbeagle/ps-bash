using System.Management.Automation;
using PsBash.Testing;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// timeout's budget (<see cref="PipelineBudget"/>) stops the nested pipeline even when it ends before the pipeline
/// starts. ps-bash-specific: the window is between the timer's start and Invoke reaching Running, which a loaded host
/// widens past a short budget. The held command cannot end on its own, so a pipeline that ends at all was stopped:
/// nothing here is measured by the clock.
/// </summary>
public class PipelineBudgetTests
{
    /// <summary>REGRESSION (Windows fleet s23e): the budget's stop landed before Invoke started and did nothing, so
    /// <c>timeout 0.3 sleep 10</c> slept 10 s and exited 0. The held command waits for an event nobody raises.</summary>
    [Fact]
    public void Budget_EndsBeforeThePipelineStarts_StillStopsIt()
    {
        using var pwsh = PwshTestFixture.Create();
        pwsh.AddScript("Wait-Event -SourceIdentifier psbash-budget-never-raised");
        var budget = new PipelineBudget(pwsh, TimeSpan.FromMilliseconds(1));
        try
        {
            Assert.True(HangGuard.SpinUntil(() => budget.Expired), "the budget never ended");
            // A pipeline stopped as it starts may return normally rather than throw (s23g/s23h): timeout decides 124
            // from Expired, so only "it was stopped" is asserted here: the held command never returns by itself.
            var run = Task.Run(() => Record.Exception(() => pwsh.Invoke()));
            Assert.True(run.Wait(HangGuard.Limit), "the pipeline ran on after its budget ended: the stop was lost");
            var ex = run.Result;
            Assert.True(ex is null or PipelineStoppedException or InvalidPowerShellStateException, $"unexpected {ex}");
        }
        finally { budget.Dispose(); }
    }

    /// <summary>A budget that outlasts the command leaves it alone: the command finishes and the budget never ends.</summary>
    [Fact]
    public void Budget_OutlastsTheCommand_LeavesItsResult()
    {
        using var pwsh = PwshTestFixture.Create();
        pwsh.AddScript("'done'");
        var budget = new PipelineBudget(pwsh, TimeSpan.FromMinutes(10));
        try
        {
            var output = pwsh.Invoke();
            Assert.Equal("done", Assert.Single(output).ToString());
            Assert.False(budget.Expired);
        }
        finally { budget.Dispose(); }
    }
}
