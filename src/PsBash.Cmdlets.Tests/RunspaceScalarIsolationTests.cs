using System.Management.Automation;
using PsBash.Core.Transpiler;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Each test runspace keeps its own shell variables, as each bash is a process of its own. xUnit runs test classes in
/// parallel in one process.
/// REGRESSION (macOS merge gate): the scalars were the process environment, so another class's loop over <c>i</c> moved
/// the counter of <c>BashVectorScriptTests.AGrownArray_ReadsAsBash</c> back and its array got 122 elements, not 100.
/// </summary>
public sealed class RunspaceScalarIsolationTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public RunspaceScalarIsolationTests(SharedPwshFixture fixture) => _fixture = fixture;

    private static string Bash(PowerShell pwsh, string bash)
        => string.Join("\n", BoundedPipeline.Invoke(pwsh, BashTranspiler.Transpile(bash)!, bash).Select(o => o?.ToString() ?? ""));

    [Fact]
    public void TwoRunspaces_LoopingOverTheSameName_EachCountOnTheirOwn()
    {
        const string loop = "a=(); for ((i=0;i<500;i++)); do a+=($i); done; echo ${#a[@]} ${a[0]} ${a[-1]}";
        var shared = _fixture.AcquireFresh();
        using var own = PwshTestFixture.Create();
        using var start = new Barrier(2);
        var runs = new[] { shared, own }.Select(pwsh => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            return Bash(pwsh, loop);
        }, TaskCreationOptions.LongRunning)).ToArray();
        Assert.Equal(["500 0 499", "500 0 499"], runs.Select(r => r.GetAwaiter().GetResult()));
    }

    [Fact]
    public void AVariable_SetOrUnsetInOneRunspace_IsUntouchedInTheOther()
    {
        var shared = _fixture.AcquireFresh();
        using var own = PwshTestFixture.Create();
        Bash(shared, "psbt_iso=shared");
        Bash(own, "psbt_iso=own");
        Assert.Equal("shared", Bash(shared, "echo $psbt_iso"));
        Bash(shared, "unset psbt_iso PATH");
        Assert.Equal("own set", Bash(own, "echo $psbt_iso ${PATH:+set}"));
        Assert.Equal("unset", Bash(shared, "echo ${PATH-unset}"));
        Assert.Null(Environment.GetEnvironmentVariable("psbt_iso"));
        Assert.NotNull(Environment.GetEnvironmentVariable("PATH"));
    }

    [Fact]
    public void AcquireFresh_DropsWhatTheTestBeforeSetAndUnset()
    {
        Bash(_fixture.AcquireFresh(), "psbt_iso_left=1; unset PATH");
        Assert.Equal("unset set", Bash(_fixture.AcquireFresh(), "echo ${psbt_iso_left-unset} ${PATH:+set}"));
    }
}
