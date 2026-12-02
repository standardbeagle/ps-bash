using System.Management.Automation;
using PsBash.Cmdlets.Media;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// avtui never replaces a file: a capture goes to the first free name (<c>clip-demo.gif</c>, <c>clip-demo-2.gif</c>…)
/// and ffmpeg runs with <c>-n</c>, so a file that appears at that name meanwhile fails the action instead of being
/// overwritten. psav's own verbs keep <c>-y</c> (an explicit <c>-o</c> is the user's choice). Oracle note (qa-rubric
/// Directive 1): ps-bash-specific; the rule is the documented one (site commands/media.mdx §avtui).
/// </summary>
public class AvTuiOutputTests
{
    private static PSObject Video(string path, double seconds = 30)
    {
        var row = new PSObject();
        row.Properties.Add(new PSNoteProperty("Path", path));
        row.Properties.Add(new PSNoteProperty("class", "video"));
        row.Properties.Add(new PSNoteProperty("Duration", seconds));
        return row;
    }

    [Fact]
    public void FreeOutput_NameIsFree_IsKept()
    {
        Assert.Equal("clip-demo.gif", FfmpegPlan.FreeOutput("clip-demo.gif", _ => false));
    }

    [Fact]
    public void FreeOutput_NameTaken_CountsUp()
    {
        var taken = new HashSet<string> { Path.Combine("m", "clip-demo.gif"), Path.Combine("m", "clip-demo-2.gif") };
        Assert.Equal(Path.Combine("m", "clip-demo-3.gif"), FfmpegPlan.FreeOutput(Path.Combine("m", "clip-demo.gif"), taken.Contains));
    }

    [Fact]
    public void NoClobber_SwapsOverwriteForNeverOverwrite()
    {
        var plan = FfmpegPlan.Gif("in.mp4", from: 0, duration: 5, fps: 12, width: 800, output: "out.gif");
        Assert.Contains("-y", plan.Arguments);

        var safe = FfmpegPlan.NoClobber(plan);

        Assert.DoesNotContain("-y", safe.Arguments);
        Assert.Contains("-n", safe.Arguments);
        Assert.Equal(plan.Arguments.Count, safe.Arguments.Count);
        Assert.Equal(plan.OutputPath, safe.OutputPath);
    }

    [Theory]
    [InlineData(AvGallery.AvTuiAction.Gif, "clip-demo")]
    [InlineData(AvGallery.AvTuiAction.Clip, "clip-demo")]
    internal void PlanFor_SecondCapture_GoesToTheNextFreeName(AvGallery.AvTuiAction action, string stem)
    {
        var first = AvGallery.PlanFor(action, Video("clip.mp4"), _ => false).Plan!;
        var taken = new HashSet<string> { first.OutputPath! };

        var second = AvGallery.PlanFor(action, Video("clip.mp4"), taken.Contains).Plan!;

        Assert.StartsWith(stem, Path.GetFileName(first.OutputPath));
        Assert.NotEqual(first.OutputPath, second.OutputPath);
        Assert.EndsWith("-2" + Path.GetExtension(first.OutputPath), second.OutputPath);
        Assert.Contains("-n", second.Arguments);
        Assert.DoesNotContain("-y", second.Arguments);
    }

    [Fact]
    public void PlanFor_UnreadableRow_IsRefusedWithTheReason()
    {
        var row = AvGallery.UnreadableRow("broken.mp4", "moov atom not found");
        var (plan, refusal) = AvGallery.PlanFor(AvGallery.AvTuiAction.Screenshot, row);
        Assert.Null(plan);
        Assert.Contains("could not be read", refusal);
    }

    [Fact]
    public void FetchMedia_MissingTarget_SaysSo()
    {
        var missing = Path.Combine(Path.GetTempPath(), "psbash-avtui-missing-" + Guid.NewGuid().ToString("N"));
        var scan = AvGallery.FetchMedia(missing, null, null, null, CancellationToken.None);
        Assert.Empty(scan.Rows);
        Assert.Contains("No such file or directory", scan.Error);
    }
}
