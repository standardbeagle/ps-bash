using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>The in-memory shortcuts of rg and grep -r must agree with the ordinary line reader.</summary>
public sealed class SearchScreenTests
{
    private static readonly byte[][] Files =
    [
        [], "\n"u8.ToArray(), "\r\n"u8.ToArray(), "one needle\ntwo"u8.ToArray(), "needle\r\nx\r"u8.ToArray(), "a\r\rneedle\r\n\n"u8.ToArray(),
        "\uFEFFneedle\n"u8.ToArray(), [.. "caf"u8, 0xE9, .. " needle\n"u8, 0xE2, 0x82], "né 😀 \u212Aelvin\n"u8.ToArray(),
        "x\0needle\n"u8.ToArray(), [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("needle\nb\n")], [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("needle\n")],
        Encoding.UTF8.GetBytes(new string('é', 20_000) + "\r\nneedle\r\n"),
    ];

    [Fact]
    public void ReadTextLines_FromMemory_GivesTheLinesTheStreamReaderGives()
    {
        foreach (var file in Files)
            foreach (bool exact in new[] { false, true })
                Assert.Equal(
                    BashFileSystem.ReadTextLines(new MemoryStream(file, writable: false), exact),   // array not visible: the reader
                    BashFileSystem.ReadTextLines(new MemoryStream(file, 0, file.Length, false, publiclyVisible: true), exact));
    }

    [Fact]
    public void Screen_NeverRulesOutAFileWithAMatchingLine()
    {
        int ruledOut = 0;
        foreach (var (pattern, options) in new[]
                 {
                     ("needle", RegexOptions.None), ("NEEDLE", RegexOptions.IgnoreCase), ("^needle$", RegexOptions.None), (@"\r$", RegexOptions.None),
                     ("^$", RegexOptions.None), ("é", RegexOptions.None), ("kelvin", RegexOptions.IgnoreCase), ("\uDCE9", RegexOptions.None),
                     ("\uFEFF", RegexOptions.None), ("absent", RegexOptions.None), (@"a\s*needle", RegexOptions.None), ("", RegexOptions.None),
                 })
        {
            var regex = new Regex(pattern, options);
            var screen = new SearchScreen([regex], SearchScreen.Literals([pattern], fixedString: false, options != RegexOptions.None));
            foreach (var file in Files)
                foreach (bool exact in new[] { false, true })
                {
                    bool matches = BashFileSystem.ReadTextLines(new MemoryStream(file, writable: false), exact).Any(l => regex.IsMatch(l.Text));
                    bool out_ = screen.RulesOut(file, exact);
                    Assert.False(matches && out_, $"/{pattern}/ in {Convert.ToHexString(file.AsSpan(0, Math.Min(file.Length, 24)))}, exact {exact}");
                    if (out_) ruledOut++;
                }
        }
        Assert.True(ruledOut > 100, $"only {ruledOut} ruled out");
    }
}
