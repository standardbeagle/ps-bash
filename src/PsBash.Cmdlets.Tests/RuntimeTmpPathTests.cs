using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// The runtime /tmp policy (<c>PsBash.Core.RuntimePath</c>): a /tmp path that reaches a cmdlet at run
/// time — the value of an expansion, which the emitter's literal rewrite never sees — names the same
/// directory as the literal rewrite (<c>PsBash.Core.ShellTmp</c>, on Windows the caller's temporary folder). Hand-written,
/// not oracle: on Linux /tmp is a real directory, the mapping is the Windows-only policy itself. Every assertion points
/// /tmp at a private directory, so nothing here depends on (or touches) a real C:\tmp. That is one value for the whole
/// process, which is why the class runs alone.
/// </summary>
[Trait("Platform", "Windows")]
[Collection(ProcessEnvironmentCollection.Name)]
public class RuntimeTmpPathTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public RuntimeTmpPathTests(SharedPwshFixture fixture) => _fixture = fixture;

    private CmdResult Run(string script) => CmdResult.Run(_fixture.AcquireFresh(), script);

    private static string NewTempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ps-bash", "tmproot-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [SkippableFact]
    public void NormalizeOperandPath_TmpRooted_MapsToTheCommandsTmp()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the /tmp mapping is the Windows policy");
        var root = NewTempRoot();
        var (tmp, scratch) = (PsBash.Core.ShellTmp.TryDir(), PsBash.Core.ShellTmp.TryScratch());
        try
        {
            PsBash.Core.ShellTmp.Adopt(root, root);
            Assert.Equal(Path.Combine(root, "a", "b.txt"), FileSystemHelpers.NormalizeOperandPath("/tmp/a/b.txt"));
            Assert.Equal(root, FileSystemHelpers.NormalizeOperandPath("/tmp"));
            Assert.Equal("/tmpx/a", FileSystemHelpers.NormalizeOperandPath("/tmpx/a"));
        }
        finally
        {
            PsBash.Core.ShellTmp.Adopt(tmp, scratch);
            Directory.Delete(root, recursive: true);
        }
    }

    // The file of `< $f` reaches cat through InputFile. cat maps /tmp once more itself, so only this shows that InputFile
    // does: `[ -e ]`, asked first about the same name, and cat would otherwise go by two different policies.
    [SkippableFact]
    public void InputFile_AnOrdinaryName_GoesThroughMapPath()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the /tmp mapping is the Windows policy");
        var root = NewTempRoot();
        var (tmp, scratch) = (PsBash.Core.ShellTmp.TryDir(), PsBash.Core.ShellTmp.TryScratch());
        try
        {
            PsBash.Core.ShellTmp.Adopt(root, root);
            Assert.Equal(Path.Combine(root, "f"), BashRuntime.InputFile("/tmp/f"));
            Assert.Equal(BashRuntime.MapPath("/c/x/f"), BashRuntime.InputFile("/c/x/f"));
            Assert.NotEqual("/c/x/f", BashRuntime.InputFile("/c/x/f"));
        }
        finally
        {
            PsBash.Core.ShellTmp.Adopt(tmp, scratch);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("-", "./-")]
    [InlineData("-n", "./-n")]
    [InlineData("f", "f")]
    public void InputFile_ANameThatBeginsWithADash_IsAFile(string name, string file)
        => Assert.Equal(file, BashRuntime.InputFile(name));

    // Each command receives /tmp/… as a RUNTIME string (a direct cmdlet call, exactly what an
    // expanded `$d/f` delivers). It must land in the folder /tmp was fixed to when the command
    // started — the file a literal /tmp/f names, and not one a TEMP changed since then names (Git Bash, side by side).
    [SkippableFact]
    public void Cmdlets_TmpRootedOperand_UseTheCommandsTmp()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the /tmp mapping is the Windows policy");
        var root = NewTempRoot();
        using var env = PsBash.Testing.ProcessEnv.Preserve("TEMP");
        var (tmp, scratch) = (PsBash.Core.ShellTmp.TryDir(), PsBash.Core.ShellTmp.TryScratch());
        try
        {
            PsBash.Core.ShellTmp.Adopt(root, root);
            var r = Run(
                "$saved = $env:TEMP; $env:TEMP = 'C:\\'; try { " +
                "Invoke-BashMkdir '/tmp/d'; Invoke-BashTouch '/tmp/d/t'; " +
                "Invoke-BashEcho x | Invoke-BashRedirect -Path '/tmp/f'; " +
                "Invoke-BashCp '/tmp/f' '/tmp/g'; Invoke-BashMv '/tmp/g' '/tmp/h'; " +
                "Invoke-BashCat '/tmp/h'; Invoke-BashFind '/tmp/d' '-name' 't'; " +
                "Invoke-BashRm '/tmp/f' " +
                "} finally { $env:TEMP = $saved }");
            r.AssertSuccess();
            Assert.True(Directory.Exists(Path.Combine(root, "d")));
            Assert.True(File.Exists(Path.Combine(root, "d", "t")));
            Assert.True(File.Exists(Path.Combine(root, "h")));
            Assert.False(File.Exists(Path.Combine(root, "f")), "rm /tmp/f did not reach the /tmp folder");
            Assert.Equal("x\n", File.ReadAllText(Path.Combine(root, "h")));
            Assert.Contains("x", r.Stdout);
            Assert.Contains("/tmp/d/t", r.Stdout.Replace('\\', '/'));   // find walked the folder's d, shown as typed
        }
        finally
        {
            PsBash.Core.ShellTmp.Adopt(tmp, scratch);
            Directory.Delete(root, recursive: true);
        }
    }
}
