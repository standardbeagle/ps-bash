using PsBash.Core;
using PsBash.Testing;
using Xunit;

namespace PsBash.Core.Tests.Transpiler;

/// <summary>
/// `cd /tmp; [[ $PWD == /tmp ]]` on a Windows CI runner: TEMP is the 8.3 spelling (C:\Users\RUNNER~1\…) but the
/// working directory the OS resolves is the long one. The two are the same directory and must both read as /tmp.
/// Oracle note: bash has no 8.3 names; this is a Windows-only spelling concern, so a hand-written test.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public class RuntimePathShortNameTests
{
    [SkippableFact]
    public void TryUnmapTmp_ShortSpelledTemp_MatchesTheLongSpelledWorkingDirectory()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "8.3 names are Windows-only");
        var root = Directory.CreateTempSubdirectory("ps-bash-a-rather-long-name-").FullName;
        var (tmp, scratch) = (ShellTmp.TryDir(), ShellTmp.TryScratch());
        try
        {
            var shortName = ShortPath.Of(root);
            Skip.If(shortName is null, ShortPath.None);
            // Not Fix: it would store the long name, and the comparison of the two spellings would not be reached.
            ShellTmp.Adopt(shortName, shortName);

            Assert.True(RuntimePath.TryUnmapTmp(root, out var bash), "long spelling of the short TEMP");
            Assert.Equal("/tmp", bash);
            Assert.True(RuntimePath.TryUnmapTmp(Path.Combine(root, "sub", "f"), out var under));
            Assert.Equal("/tmp/sub/f", under);
            Assert.True(RuntimePath.TryUnmapTmp(BashPath.ToShell(root) + "/sub", out var shell), "$PWD's forward-slash form");
            Assert.Equal("/tmp/sub", shell);
            Assert.False(RuntimePath.TryUnmapTmp(root + "x", out _), "a sibling sharing the prefix is not /tmp");
        }
        finally
        {
            ShellTmp.Adopt(tmp, scratch);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // One spelling for /tmp, mktemp and pwd: the long one, which the OS answers with once a command stands in the folder.
    // A folder that is not there yet has no short name of its own; the one above it has.
    [SkippableTheory]
    [InlineData("")]
    [InlineData(@"\not there yet")]
    public void AShortSpelledTemp_IsTheLongSpelledFolder(string below)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "8.3 names are Windows-only");
        var root = Directory.CreateTempSubdirectory("ps-bash-a-rather-long-name-").FullName;
        var (tmp, scratch) = (ShellTmp.TryDir(), ShellTmp.TryScratch());
        try
        {
            var shortName = ShortPath.Of(root);
            Skip.If(shortName is null, ShortPath.None);
            string? Get(string name) => name == "TEMP" ? shortName + below : null;

            Assert.Equal(root + below, TempFolder.Find(Get));
            ShellTmp.Fix(Get);
            Assert.Equal(root + below + @"\f", RuntimePath.Map("/tmp/f"));
            Assert.Equal(root + below, ShellTmp.Scratch());
        }
        finally
        {
            ShellTmp.Adopt(tmp, scratch);
            try { Directory.Delete(root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* best effort */ }
        }
    }
}
