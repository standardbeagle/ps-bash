using System.Diagnostics;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// The terminal-free rules shared by the list TUIs (Show-Styled, gtui, avtui): focus by identity across a re-fetch,
/// the scrolling viewport, the position indicator, one-line row text, and when a TUI may take the terminal.
/// Oracle note (qa-rubric Directive 1): ps-bash-specific TUI behaviour; the expected values are the documented rules
/// (site guides/interactive-tui.mdx), not a bash oracle.
/// </summary>
public class TuiListTests
{
    // ── focus by identity (avtui wrong-file bug: an action inserted a row above the focus) ─────────

    [Fact]
    public void Refocus_RowInsertedAbove_KeepsTheSameFile()
    {
        // Focus on "clip.mp4" at index 1; the re-fetch lists the new screenshot first (newest-first).
        var after = new[] { "/m/clip-shot.png", "/m/tone.mp3", "/m/clip.mp4" };
        Assert.Equal(2, TuiList.Refocus(after, "/m/clip.mp4", fallback: 1));
    }

    [Fact]
    public void Refocus_RowGone_FallsBackToTheSameIndexClamped()
    {
        Assert.Equal(1, TuiList.Refocus(new[] { "a", "b" }, "gone", fallback: 5));
        Assert.Equal(0, TuiList.Refocus(new[] { "a", "b" }, null, fallback: 0));
        Assert.Equal(-1, TuiList.Refocus(Array.Empty<string>(), "a", fallback: 0));
    }

    // ── viewport ────────────────────────────────────────────────────────────────────────────────

    private static int One(int _) => 1;

    [Fact]
    public void ScrollTop_FiftyRowsIn23Lines_FocusOnRow40IsOnScreen()
    {
        // The eval's case: 50 rows at 24 lines (one footer line) with the focus at row 40 (index 39).
        var top = TuiList.ScrollTop(50, focus: 39, top: 0, One, available: 23);
        var last = TuiList.LastVisible(50, top, One, 23);
        Assert.Equal(17, top);
        Assert.Equal(39, last);
    }

    [Fact]
    public void ScrollTop_FocusAlreadyVisible_DoesNotMove()
    {
        Assert.Equal(10, TuiList.ScrollTop(50, focus: 15, top: 10, One, available: 20));
    }

    [Fact]
    public void ScrollTop_FocusAboveTheTop_BecomesTheTop()
    {
        Assert.Equal(3, TuiList.ScrollTop(50, focus: 3, top: 10, One, available: 20));
    }

    [Fact]
    public void ScrollTop_TallerTerminal_FillsFromAbove()
    {
        // Scrolled to the end of 30 rows at 10 lines, then the window grows to 40 lines: every row fits, top is 0.
        Assert.Equal(0, TuiList.ScrollTop(30, focus: 29, top: 20, One, available: 40));
    }

    [Fact]
    public void ScrollTop_ExpandedRowsCountTheirDetailLines()
    {
        // Row 0 is expanded with 9 detail lines (10 lines); 12 lines available; focus on row 3 needs rows 0..3 = 13.
        int H(int i) => i == 0 ? 10 : 1;
        Assert.Equal(1, TuiList.ScrollTop(20, focus: 3, top: 0, H, available: 12));
    }

    [Fact]
    public void ScrollTop_FocusRowTallerThanTheScreen_IsItsOwnTop()
    {
        int H(int i) => i == 5 ? 100 : 1;
        Assert.Equal(5, TuiList.ScrollTop(20, focus: 5, top: 0, H, available: 10));
    }

    [Fact]
    public void ScrollTop_EndOfTenThousandRows_MeasuresOnlyAScreenOfRows()
    {
        // "Immediate" is the work done, counted: an End jump measures the rows near the focus (a screen's worth), not
        // all 10,000 from the old top. Counting the height calls is the property; timing 1000 jumps measured the box.
        var measured = 0;
        int Counted(int i) { measured++; return One(i); }

        var top = TuiList.ScrollTop(10_000, focus: 9_999, top: 0, Counted, available: 22);

        Assert.Equal(9_978, top);
        Assert.InRange(measured, 1, 2 * 22 + 2);
    }

    [Fact]
    public void LastVisible_ShowsAtLeastTheTopRow()
    {
        Assert.Equal(4, TuiList.LastVisible(10, 4, i => 50, available: 10));
        Assert.Equal(9, TuiList.LastVisible(10, 0, One, available: 30));
        Assert.Equal(-1, TuiList.LastVisible(0, 0, One, available: 30));
    }

    [Theory]
    [InlineData(TuiNav.Down, 5, 6)]
    [InlineData(TuiNav.Up, 0, 0)]
    [InlineData(TuiNav.PageDown, 5, 25)]
    [InlineData(TuiNav.PageDown, 40, 49)]
    [InlineData(TuiNav.PageUp, 5, 0)]
    [InlineData(TuiNav.Home, 30, 0)]
    [InlineData(TuiNav.End, 3, 49)]
    [InlineData(TuiNav.None, 7, 7)]
    internal void Move_ClampsToTheList(TuiNav nav, int from, int expected)
    {
        Assert.Equal(expected, TuiList.Move(from, 50, nav, page: 20));
    }

    [Theory]
    [InlineData(ConsoleKey.DownArrow, '\0', TuiNav.Down)]
    [InlineData(ConsoleKey.J, 'j', TuiNav.Down)]
    [InlineData(ConsoleKey.UpArrow, '\0', TuiNav.Up)]
    [InlineData(ConsoleKey.K, 'k', TuiNav.Up)]
    [InlineData(ConsoleKey.PageDown, '\0', TuiNav.PageDown)]
    [InlineData(ConsoleKey.PageUp, '\0', TuiNav.PageUp)]
    [InlineData(ConsoleKey.Home, '\0', TuiNav.Home)]
    [InlineData(ConsoleKey.End, '\0', TuiNav.End)]
    [InlineData(ConsoleKey.S, 's', TuiNav.None)]
    internal void NavOf_MapsNavigationKeys(ConsoleKey key, char ch, TuiNav expected)
    {
        Assert.Equal(expected, TuiList.NavOf(key, ch));
    }

    [Theory]
    [InlineData(0, 5, 0, 4, "[1/5]")]
    [InlineData(39, 50, 17, 39, "[40/50 rows 18-40]")]
    [InlineData(0, 0, 0, -1, "[0/0]")]
    public void Position_ShowsWhereTheViewIs(int focus, int count, int first, int last, string expected)
    {
        Assert.Equal(expected, TuiList.Position(focus, count, first, last));
    }

    // ── one screen line per row ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Fit_NameWithNewline_StaysOneLine()
    {
        Assert.Equal("?? new\\nline.txt", TuiList.Fit("?? new\nline.txt", 80));
        Assert.Equal("a\\tb\\x1bc", TuiList.Fit("a\tb\u001bc", 80));
    }

    [Fact]
    public void Fit_LongText_IsCutToTheWidthWithAnEllipsis()
    {
        var fit = TuiList.Fit(new string('x', 100), 40);
        Assert.Equal(40, TextWidth.Of(fit));
        Assert.EndsWith("…", fit);
    }

    [Fact]
    public void Fit_WideCharacters_CountTwoCells()
    {
        var fit = TuiList.Fit(new string('漢', 30), 21);
        Assert.True(TextWidth.Of(fit) <= 21, fit);
        Assert.EndsWith("…", fit);
    }

    [Fact]
    public void Fit_ShortText_IsUnchanged()
    {
        Assert.Equal("ünïcödé.txt", TuiList.Fit("ünïcödé.txt", 40));
    }

    // ── when a TUI may take the terminal ────────────────────────────────────────────────────────

    [Fact]
    public void WhyNotInteractive_TerminalOnBothSides_Opens()
    {
        Assert.Null(TuiList.WhyNotInteractive(false, false, false, false, pipelinePosition: 2, pipelineLength: 2));
    }

    [Theory]
    // `Show-Styled | cat`, `$(gtui)` (the capture is a stage after it), `gtui > f` (Invoke-BashRedirect stage).
    [InlineData(false, false, false, false, 1, 2, "stdout")]
    // the host's stdout is a pipe (`ps-bash -c`, tests)
    [InlineData(false, false, false, true, 1, 1, "stdout")]
    // `gtui < /dev/null`, `gtui <<< x`: a stdin scope
    [InlineData(false, true, false, false, 1, 1, "stdin")]
    // `echo x | gtui`: data piped into a TUI that does not view it
    [InlineData(false, false, true, false, 2, 2, "stdin")]
    // the host's stdin is redirected
    [InlineData(true, false, false, false, 1, 1, "stdin")]
    public void WhyNotInteractive_RefusesWhenEitherSideIsNotTheTerminal(
        bool stdinRedirected, bool stdinScope, bool pipedInput, bool stdoutRedirected, int pos, int len, string side)
    {
        var why = TuiList.WhyNotInteractive(stdinRedirected, stdinScope, pipedInput, stdoutRedirected, pos, len);
        Assert.NotNull(why);
        Assert.StartsWith(side, why);
    }

    [Fact]
    public void WhyNotInteractive_LastInsideABlockThatIsPiped_RefusesStdout()
    {
        // `x=$(cd /; gtui)`: gtui ends the inner pipeline, but the `& { }` around it feeds ConvertTo-BashCapture.
        var why = TuiList.WhyNotInteractive(false, false, false, false, 1, 1, enclosingStageFeedsAnother: true);
        Assert.Equal("stdout is not a terminal", why);
    }

    [Fact]
    public void AnyFrameFeedsAnother_HostPipesTheTypedLineIntoOutDefault_StillOpens()
    {
        // `1..50 | Show-Styled` at a pwsh prompt (Import-Module PsBash): ConsoleHost runs `<line> | Out-Default`, so the
        // outermost frame is at 1 of 2. That is the host's own output, not a stage the user wrote.
        Assert.False(TuiList.AnyFrameFeedsAnother(new[] { (1, 2) }));
        Assert.False(TuiList.AnyFrameFeedsAnother(new[] { (1, 1), (1, 2) }));
        Assert.False(TuiList.AnyFrameFeedsAnother(Array.Empty<(int, int)>()));
    }

    [Fact]
    public void AnyFrameFeedsAnother_BlockInsideTheScriptIsPiped_Refuses()
    {
        // `x=$(cd /; gtui)`: the `& { }` frame (1 of 2, into ConvertTo-BashCapture) sits inside the script's frame.
        Assert.True(TuiList.AnyFrameFeedsAnother(new[] { (1, 2), (1, 1) }));
        Assert.True(TuiList.AnyFrameFeedsAnother(new[] { (1, 1), (1, 2), (1, 2) }));
    }

    [Fact]
    public void CtrlC_ReadAsAKey_IsRecognised()
    {
        Assert.True(TuiTerminal.IsCtrlC(new ConsoleKeyInfo('\x03', ConsoleKey.C, false, false, true)));
        Assert.True(TuiTerminal.IsCtrlC(new ConsoleKeyInfo('\x03', 0, false, false, false)));
        Assert.False(TuiTerminal.IsCtrlC(new ConsoleKeyInfo('c', ConsoleKey.C, false, false, false)));
    }
}
