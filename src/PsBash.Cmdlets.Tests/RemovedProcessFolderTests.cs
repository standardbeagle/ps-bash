using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Which removed folder the process stands in (<c>SessionDirectory</c>), from what the kernel says; nothing is removed here.
/// Oracle: proc(5) and the kernel's d_path: the name with <c> (deleted)</c> after it.
/// </summary>
public class RemovedProcessFolderTests
{
    /// <summary>
    /// A program may inherit the process's removed folder only where that is the session's own: Linux says which one it was.
    /// From another one, <c>../f</c> is a file beside that one.
    /// </summary>
    [SkippableTheory]
    [InlineData("/q/x (deleted)", "/q/x", true)]
    [InlineData("/q/x (deleted)", "/q/x/", true)]
    [InlineData("/q/x (deleted) (deleted)", "/q/x (deleted)", true)]
    [InlineData("/q/b (deleted)", "/q/x", false)]
    [InlineData("/q/x/y (deleted)", "/q/x", false)]
    [InlineData("/q/x (deleted)", "/q/x (deleted)", false)]   // x was removed, not `x (deleted)`
    [InlineData("/q/x", "/q/x", false)]
    [InlineData("(unreachable)/q/x", "/q/x", false)]
    [InlineData(null, "/q/x", false)]                          // no Linux, or no /proc: it cannot be shown
    public void TheProcessStandsInTheSessionsRemovedFolder_OnlyWhereItIsShown(string? link, string folder, bool stands)
    {
        Skip.If(OperatingSystem.IsWindows(), "a folder in use cannot be removed on Windows");
        Assert.Equal(stands, SessionDirectory.IsRemoved(link, folder));
    }

    /// <summary>The kernel names the folder itself, the session the link it went by.</summary>
    [SkippableFact]
    public void ThroughALink_TheSessionsRemovedFolderIsTheSameOne()
    {
        Skip.If(OperatingSystem.IsWindows(), "a folder in use cannot be removed on Windows");
        string own = Directory.CreateTempSubdirectory("psbash-link-").FullName, link = Path.Combine(own, "zlink");
        string physical = PsBash.Core.PhysicalPath.Of(own);
        try
        {
            File.CreateSymbolicLink(link, Path.Combine(physical, "znever"));
            Assert.True(SessionDirectory.IsRemoved(Path.Combine(physical, "znever") + " (deleted)", link));
            Assert.False(SessionDirectory.IsRemoved(Path.Combine(physical, "zlink") + " (deleted)", link));
        }
        finally
        {
            File.Delete(link);
            Directory.Delete(own);
        }
    }
}
