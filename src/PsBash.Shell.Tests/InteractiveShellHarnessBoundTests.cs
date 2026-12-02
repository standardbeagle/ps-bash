using Xunit;

namespace PsBash.Shell.Tests;

/// <summary>
/// The interactive harness's cold-start bound is a floor: a test may wait longer, never shorter (a 15 s override timed
/// out a correct shell's first prompt on a loaded fleet host). Harness rule, no bash equivalent.
/// </summary>
public class InteractiveShellHarnessBoundTests
{
    /// <summary>What a start is bounded by when nothing longer is asked for: the larger of the harness default and the
    /// hang guard (a start bound is only a hang guard; it never fails a slow start).</summary>
    private static TimeSpan Floor => InteractiveShellHarness.DefaultStartTimeout > PsBash.Testing.HangGuard.Limit
        ? InteractiveShellHarness.DefaultStartTimeout : PsBash.Testing.HangGuard.Limit;

    [Fact]
    public void StartBound_ShorterRequest_IsTheFloor()
        => Assert.Equal(Floor, InteractiveShellHarness.StartBound(InteractiveShellHarness.DefaultStartTimeout - TimeSpan.FromSeconds(1)));

    [Fact]
    public void StartBound_LongerRequest_IsKept()
    {
        var longer = Floor + TimeSpan.FromSeconds(30);
        Assert.Equal(longer, InteractiveShellHarness.StartBound(longer));
    }

    [Fact]
    public void StartBound_NoRequest_IsTheFloor()
        => Assert.Equal(Floor, InteractiveShellHarness.StartBound(null));
}
