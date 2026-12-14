using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <c>-B SIZE</c> / <c>--block-size=SIZE</c> as GNU du reads and prints it. Expected text is GNU coreutils 9.7's output of
/// <c>du --apparent-size -B SIZE</c> on a 3000000-byte and a 500-byte file, and its message for a size it rejects.
/// REGRESSION: du refused the option (exit 2), so <c>du -sBM d 2>/dev/null</c> printed nothing.
/// </summary>
public class GnuBlockSizeTests
{
    [Theory]
    [InlineData("1", "3000000", "500")]
    [InlineData("1K", "2930", "1")]
    [InlineData("K", "2930K", "1K")]
    [InlineData("k", "2930K", "1K")]
    [InlineData("M", "3M", "1M")]
    [InlineData("m", "3M", "1M")]
    [InlineData("MB", "3MB", "1MB")]
    [InlineData("MiB", "3MiB", "1MiB")]
    [InlineData("KB", "3000kB", "1kB")]
    [InlineData("kB", "3000kB", "1kB")]
    [InlineData("1MB", "3", "1")]
    [InlineData("1kB", "3000", "1")]
    [InlineData("1KD", "3000", "1")]
    [InlineData("G", "1G", "1G")]
    [InlineData("E", "1E", "1E")]
    [InlineData("2000", "1500", "1")]
    [InlineData("+5", "600000", "100")]
    [InlineData("010", "375000", "63")]
    [InlineData("0x10", "187500", "32")]
    [InlineData("'1", "3000000", "500")]
    [InlineData("si", "3.0M", "500")]
    [InlineData("human-readable", "2.9M", "500")]
    [InlineData("human", "2.9M", "500")]
    public void Prints(string spec, string large, string small)
    {
        Assert.True(GnuBlockSize.TryParse(spec, "-B", out var size, out var error), error);
        Assert.Equal(large, size.Format(3000000));
        Assert.Equal(small, size.Format(500));
        Assert.Equal("0", size.Format(0).TrimEnd('K', 'k', 'M', 'G', 'E', 'i', 'B'));
    }

    [Theory]
    [InlineData("", "invalid -B argument ''")]
    [InlineData("0", "invalid -B argument '0'")]
    [InlineData("x", "invalid -B argument 'x'")]
    [InlineData("-1", "invalid -B argument '-1'")]
    [InlineData("D", "invalid -B argument 'D'")]
    [InlineData("5q", "invalid suffix in -B argument '5q'")]
    [InlineData("5b", "invalid suffix in -B argument '5b'")]
    [InlineData("1e", "invalid suffix in -B argument '1e'")]
    [InlineData("1B", "invalid suffix in -B argument '1B'")]
    [InlineData("1R", "invalid suffix in -B argument '1R'")]
    [InlineData("Ki", "invalid suffix in -B argument 'Ki'")]
    [InlineData("Mk", "invalid suffix in -B argument 'Mk'")]
    [InlineData("1.5M", "invalid suffix in -B argument '1.5M'")]
    [InlineData("1KiBx", "invalid suffix in -B argument '1KiBx'")]
    [InlineData("p", "invalid suffix in -B argument 'p'")]
    [InlineData("Y", "-B argument 'Y' too large")]
    [InlineData("Z", "-B argument 'Z' too large")]
    [InlineData("99999999999999999999", "-B argument '99999999999999999999' too large")]
    public void Rejects(string spec, string message)
    {
        Assert.False(GnuBlockSize.TryParse(spec, "-B", out _, out var error));
        Assert.Equal(message, error);
    }
}
