using System.Text.RegularExpressions;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// A pipeline that needs a hang guard goes through <see cref="BoundedPipeline"/>, which stops it on a hang so the
/// class's shared runspace is not left busy, and bounds it only by <see cref="PsBash.Testing.HangGuard.Limit"/>. A
/// hand-rolled <c>Task.Run(() =&gt; pwsh...Invoke())</c> + <c>Wait(bound)</c> leaves the runspace running on a hang and
/// invites a per-test bound in seconds, which measured the machine's load (on Windows every script-to-.NET call waits
/// on the process-wide AMSI lock other classes' compiles hold: <c>GrepStreamingTests.Context_Before_ManyRecords_OnlyTheWindow</c>
/// failed its 60 s bound in 3 of 4 gate runs while taking about 1 s alone).
/// Oracle note (qa-rubric Directive 1): a repo-structure invariant with no bash equivalent.
/// </summary>
public class BoundedPipelineGuardTests
{
    private static string TestProjectDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
                return Path.Combine(dir.FullName, "src", "PsBash.Cmdlets.Tests");
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repo root (the dir with CLAUDE.md) not found.");
    }

    private static IEnumerable<(string Name, string Text)> Sources()
    {
        foreach (var file in Directory.EnumerateFiles(TestProjectDir(), "*.cs", SearchOption.TopDirectoryOnly))
            yield return (Path.GetFileName(file), File.ReadAllText(file));
    }

    /// <summary>A PowerShell invocation started so that the caller can wait on it with a timeout.</summary>
    internal static readonly Regex HandRolledAsyncInvoke = new(
        @"Task\.Run\s*\(\s*\(\s*\)\s*=>\s*\w+(?:\.\w+)*\.AddScript\b|\.BeginInvoke\s*\(",
        RegexOptions.Compiled);

    [Fact]
    public void TimedPipelines_GoThroughBoundedPipeline()
    {
        var offenders = Sources()
            .Where(s => s.Name is not ("BoundedPipeline.cs" or "BoundedPipelineGuardTests.cs"))
            .Where(s => HandRolledAsyncInvoke.IsMatch(s.Text))
            .Select(s => s.Name)
            .ToArray();

        Assert.True(offenders.Length == 0,
            "Run a pipeline that needs a hang guard with BoundedPipeline.Invoke (it stops the pipeline on a "
            + "hang) instead of a hand-rolled Task.Run/BeginInvoke + Wait: " + string.Join(", ", offenders));
    }

    [Theory]
    [InlineData("var task = Task.Run(() => pwsh.AddScript(script).Invoke());", true)]
    [InlineData("var run = Task.Run( () => _fixture.Pwsh.AddScript(s).Invoke());", true)]
    [InlineData("var async = pwsh.BeginInvoke();", true)]
    [InlineData("var r = pwsh.AddScript(script).Invoke();", false)]
    [InlineData("var err = Task.Run(() => child.StandardError!.ReadToEnd());", false)]
    public void HandRolledAsyncInvoke_Detects(string line, bool expected)
    {
        Assert.Equal(expected, HandRolledAsyncInvoke.IsMatch(line));
    }
}
