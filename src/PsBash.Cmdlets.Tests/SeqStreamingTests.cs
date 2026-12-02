using System.Runtime.CompilerServices;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <c>seq</c> must not materialize its range: <c>seq 1 N | head -n 1</c> formats a value or two, not N, on both the
/// fused lane and the unfused PowerShell pipeline. Asserted by COUNTING the values seq formatted for the range
/// (<see cref="SeqCore.FormattedUpTo"/>, keyed by a last value no other test uses), not by how long the run took: a
/// materializing seq formats all <see cref="Last"/> of them however fast the machine is.
/// </summary>
public class SeqStreamingTests : IClassFixture<SharedPwshFixture>
{
    /// <summary>The range's last value: large, and used by no other test, so the count is this test's alone.</summary>
    private const long Last = 123_456_789;

    /// <summary>Few enough that only a streaming seq stays under it; head may let one or two more through.</summary>
    private const long StreamingMost = 1_000;

    private readonly SharedPwshFixture _fixture;
    public SeqStreamingTests(SharedPwshFixture fixture) { _fixture = fixture; }

    private string[] Run(string script)
    {
        var result = BoundedPipeline.Invoke(_fixture.AcquireFresh(), script,
            "pipeline did not terminate: seq is not streaming");
        return result.Select(o => o?.ToString() ?? "").ToArray();
    }

    /// <summary>Runs <paramref name="script"/> and returns its output and how many values seq formatted for 1..<see cref="Last"/>.</summary>
    private (string[] Lines, long Formatted) RunCounted(string script)
    {
        var count = new StrongBox<long>();
        Assert.True(SeqCore.FormattedUpTo.TryAdd(Last, count), "another run is watching the same range");
        try { return (Run(script), Interlocked.Read(ref count.Value)); }
        finally { SeqCore.FormattedUpTo.TryRemove(Last, out _); }
    }

    [Fact]
    public void Seq_HugeRange_UnfusedPipeline_HeadStopsEarly()
    {
        var (lines, formatted) = RunCounted($"Invoke-BashSeq 1 {Last} | Invoke-BashHead -n 1 | ForEach-Object {{ $_.BashText }}");
        Assert.Equal(new[] { "1" }, lines);
        Assert.InRange(formatted, 1, StreamingMost);
    }

    [Fact]
    public void Seq_HugeRange_FusedLane_HeadStopsEarly()
    {
        var (lines, formatted) = RunCounted(
            $"Invoke-BashFusedPipeline {{ Invoke-BashSeq 1 {Last} | Invoke-BashHead -n 1 }} | ForEach-Object {{ \"$_\" }}");
        Assert.Equal(new[] { "1" }, lines.Select(l => l.Trim()).ToArray());
        Assert.InRange(formatted, 1, StreamingMost);
    }

    [Fact]
    public void Seq_FormattingUnchanged_WidthSeparatorFloat()
    {
        var lines = Run(
            "(Invoke-BashSeq -w 8 11 | Select-Object -Last 2 | ForEach-Object { $_.BashText }); " +
            "Invoke-BashSeq -s ',' 3; " +
            "(Invoke-BashSeq 0 0.25 1 | ForEach-Object { $_.BashText }) -join ' '");
        Assert.Equal(new[] { "10", "11", "1,2,3", "0.00 0.25 0.50 0.75 1.00" }, lines);
    }
}
