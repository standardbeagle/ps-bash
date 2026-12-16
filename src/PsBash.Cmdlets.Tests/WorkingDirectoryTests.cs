using PsBash.Core;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>Why the OS refused a working directory, in bash's words. ps-bash-specific: Windows' path limit has no bash oracle.</summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public class WorkingDirectoryTests
{
    [Fact]
    public void Reason_NamesWhatBashNames()
    {
        Assert.StartsWith("File name too long", WorkingDirectory.Reason(new PathTooLongException()));
        Assert.StartsWith("File name too long", WorkingDirectory.Reason(new IOException("x", unchecked((int)0x800700CE))));
        Assert.Equal("Permission denied", WorkingDirectory.Reason(new UnauthorizedAccessException()));
        Assert.Equal("No such file or directory", WorkingDirectory.Reason(new DirectoryNotFoundException()));
    }

    [Fact]
    public void TryEnter_MissingDirectory_MovesNothing()
    {
        var before = Environment.CurrentDirectory;
        Assert.Equal("No such file or directory", WorkingDirectory.TryEnter(Path.Combine(Path.GetTempPath(), "psbash-none-" + Guid.NewGuid().ToString("N"))));
        Assert.Equal(before, Environment.CurrentDirectory);
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void TryEnter_PastTheWindowsLimit_IsFileNameTooLong()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows' MAX_PATH");
        var before = Environment.CurrentDirectory;
        var root = Path.Combine(Path.GetTempPath(), "psbash-long-" + Guid.NewGuid().ToString("N")[..8]);
        var dir = root;
        while (dir.Length < 280) dir = Path.Combine(dir, new string('d', 60));
        Directory.CreateDirectory(dir);
        try
        {
            var why = WorkingDirectory.TryEnter(dir);
            Skip.If(why is null, "this machine allows long working directories");
            Assert.StartsWith("File name too long", why);
            Assert.Equal(before, Environment.CurrentDirectory);
        }
        finally
        {
            Environment.CurrentDirectory = before;
            FileSystemHelpers.DeleteDirectoryForce(root);
        }
    }

    [Fact]
    public void ProgramFile_PastTheWindowsLimit_IsNotStarted()
    {
        var plan = ProgramFile.Plan(@"C:\" + new string('p', 260) + ".exe");
        if (!OperatingSystem.IsWindows()) { Assert.False(plan?.PathTooLong ?? false); return; }
        Assert.True(plan!.PathTooLong);
        Assert.False(plan.Runnable);
        Assert.Contains("File name too long", plan.StandInScript("p.exe"));
        Assert.Contains("= 126", plan.StandInScript("p.exe"));
    }
}
