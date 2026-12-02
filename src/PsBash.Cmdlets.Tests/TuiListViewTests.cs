using System.Management.Automation;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// The list view behind Show-Styled / gtui / avtui (Strata builds only): the focus follows the row's identity across
/// a re-fetch, and only the visible window is rendered. Oracle note (qa-rubric Directive 1): ps-bash-specific TUI
/// behaviour; the expected values are the documented rules (site guides/interactive-tui.mdx).
/// </summary>
public class TuiListViewTests
{
    private static PSObject Media(string path)
    {
        var o = new PSObject();
        o.Properties.Add(new PSNoteProperty("Path", path));
        o.Properties.Add(new PSNoteProperty("BashText", Path.GetFileName(path)));
        o.Properties.Add(new PSNoteProperty("class", "video"));
        return o;
    }

    private static StyledInteractiveSession.ListView View()
        => new("Row { color: white; }", r => r.Properties["BashText"].Value!.ToString()!,
            r => r.Properties["Path"]?.Value?.ToString(), "class", property: null);

    [Fact]
    public void SetRows_RowInsertedAboveTheFocus_FocusStaysOnTheSameFile()
    {
        var view = View();
        view.SetRows(new List<PSObject> { Media("/m/a.mp4"), Media("/m/clip.mp4"), Media("/m/z.mp4") });
        view.Navigate(TuiNav.Down, 10);
        Assert.Equal("/m/clip.mp4", view.Current!.Properties["Path"].Value);

        // the re-probe after a capture: a new artifact is listed first (newest first), every row is a new object
        view.SetRows(new List<PSObject> { Media("/m/clip-demo.mp4"), Media("/m/a.mp4"), Media("/m/clip.mp4"), Media("/m/z.mp4") });

        Assert.Equal("/m/clip.mp4", view.Current!.Properties["Path"].Value);
        Assert.Equal(2, view.Focus);
    }

    [Fact]
    public void Render_TenThousandRows_BuildsOnlyTheWindow()
    {
        var view = View();
        var rows = Enumerable.Range(0, 10_000).Select(i => Media($"/m/f{i}.mp4")).ToList();
        view.SetRows(rows);
        view.Navigate(TuiNav.End, 20);

        var lines = view.Render(80, 20);

        Assert.True(lines.Count <= 20);
        Assert.Contains(lines, l => l.Contains("> f9999.mp4"));
        Assert.Equal("[10000/10000 rows 9981-10000]", view.Position);
    }
}
