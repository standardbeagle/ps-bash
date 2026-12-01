using System.Collections.ObjectModel;
using System.Management.Automation;
using PsBash.Testing;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Runs a script that must END (a streaming command that stops its upstream, a program that must not wait on
/// stdin) under the project's hang guard (<see cref="HangGuard.Limit"/>), so a hang fails one test instead of wedging
/// the suite. The bound is ONLY a hang guard, minutes above any load: no test here judges speed by it. "It streams" is
/// shown by what the run produced or counted (a producer that cannot end on its own, a count of values made), never by
/// how fast it ended. Pinned by <see cref="BoundedPipelineGuardTests"/>.
///
/// <para>On a hang the pipeline is STOPPED before the test fails: left running it keeps the class's shared
/// runspace busy, and every later test in the class then fails in under a millisecond, hiding which one
/// hung.</para>
/// </summary>
internal static class BoundedPipeline
{
    /// <param name="what">Names the failure: what did not finish, and what that would mean.</param>
    public static Collection<PSObject> Invoke(PowerShell pwsh, string script, string what)
    {
        var task = Task.Run(() => pwsh.AddScript(script).Invoke());
        if (!task.Wait(HangGuard.Limit))
        {
            pwsh.Stop();
            task.Wait(HangGuard.Limit);
            pwsh.Commands.Clear();
            Assert.Fail($"{what}: the pipeline did not finish within the hang guard ({HangGuard.Limit}): {script}");
        }
        pwsh.Commands.Clear();
        return task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Start <paramref name="script"/>, block in <paramref name="waitUntilReady"/> until it reached the state under
    /// test (a child is running, a wait has begun), then STOP it (what Ctrl+C does) and require the pipeline to end.
    /// The script must be one that cannot end on its own (it holds for hours or forever), so ending at all proves the
    /// stop ended it. A pipeline that never ends is abandoned (its runspace stays busy), so give each such test a fresh
    /// <c>AcquireFresh</c> runspace.
    /// </summary>
    public static void StopWhenReady(PowerShell pwsh, string script, Action waitUntilReady, string what)
    {
        var task = Task.Run(() =>
        {
            try { pwsh.AddScript(script).Invoke(); }
            catch (PipelineStoppedException) { /* the expected end */ }
        });
        try { waitUntilReady(); }
        catch
        {
            pwsh.Stop();
            task.Wait(HangGuard.Limit);
            pwsh.Commands.Clear();
            throw;
        }
        Assert.False(task.IsCompleted, $"{what}: the pipeline ended before the stop; nothing was tested: {script}");
        var stop = Task.Run(pwsh.Stop);
        bool ended = task.Wait(HangGuard.Limit) && stop.Wait(HangGuard.Limit);
        Assert.True(ended, $"{what}: the pipeline did not end after the stop (hang guard {HangGuard.Limit}): {script}");
        pwsh.Commands.Clear();
    }
}
