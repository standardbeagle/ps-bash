using PsBash.Core.Parser;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// cd never reports success without having moved, whatever went wrong with its word. The emitted cd runs here with
/// another expression in place of its target: one that yields nothing, or fails and leaves the variable as the last cd
/// left it. That stands for every form of a word nobody thought of. The forms known are in
/// <c>Differential.Tests/CdQuotedWordTests</c>.
/// </summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public class CdGuardTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public CdGuardTests(SharedPwshFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData("''")]
    [InlineData("$null")]
    [InlineData("$()")]
    [InlineData("@()")]
    [InlineData("nosuchcommand_psb")]
    [InlineData("./nosuch/command_psb")]
    [InlineData("$(nosuchcommand_psb)")]
    [InlineData("$([int]'x')")]
    [InlineData("(1 / 0)")]
    public void ATargetThatCameOutEmpty_IsAnErrorAndMovesNothing(string target)
    {
        const string word = "$(& { [string]$args[0] } \"$env:x/y\")";
        string cd = PsEmitter.Transpile("cd $x/y")!;
        Assert.Contains("$__psbash_cd_target = " + word, cd);
        string dir = Directory.CreateTempSubdirectory("psb-cd-").FullName, before = Environment.CurrentDirectory;
        string here = Path.Combine(dir, "here"), other = Path.Combine(dir, "other");
        Directory.CreateDirectory(here);
        Directory.CreateDirectory(other);
        try
        {
            string enter = PsEmitter.Transpile("cd '" + here.Replace('\\', '/') + "'")!;
            // The variable holds the last cd's target; a second folder makes a move there visible.
            var r = CmdResult.Run(_fixture.AcquireFresh(), enter + "; $__psbash_cd_target = '" + other + "'; "
                + cd.Replace(word, target) + "; \"$global:LASTEXITCODE|$((Get-Location).ProviderPath -eq '" + here + "')|$([System.IO.Directory]::GetCurrentDirectory().EndsWith('here'))\"");

            Assert.Equal("1|True|True", r.Lines[^1]);
            Assert.Contains("cd: null directory", r.Stderr);
        }
        finally
        {
            SharedPwshFixture.RestoreProcessWorkingDirectory(before);
            Directory.Delete(here);
            Directory.Delete(other);
            Directory.Delete(dir);
        }
    }

    /// <summary>
    /// A pattern in cd's word (<c>cd ./'a'*</c>): bash enters the one match and refuses two. ps-bash does not expand it and
    /// says there is no such folder; whichever it does, status 0 means that it moved.
    /// </summary>
    [Theory]
    [InlineData("./'a'*")]
    [InlineData("./'x'*")]
    [InlineData("a*")]
    [InlineData("x*")]
    [InlineData("*")]
    [InlineData("\"$PWD\"/a*")]
    [InlineData("\"$PWD\"/x*")]
    [InlineData("a[b]c")]
    [InlineData("{abc,xone}")]
    public void APattern_NeverSucceedsWithoutMoving(string word)
    {
        string dir = Directory.CreateTempSubdirectory("psb-cd-").FullName, before = Environment.CurrentDirectory;
        string[] folders = ["abc", "xone", "xtwo"];
        foreach (var f in folders) Directory.CreateDirectory(Path.Combine(dir, f));
        try
        {
            var r = CmdResult.Run(_fixture.AcquireFresh(), PsEmitter.Transpile("cd '" + dir.Replace('\\', '/') + "'; cd " + word)
                + "; \"$global:LASTEXITCODE|$((Get-Location).ProviderPath -eq '" + dir + "')\"");
            Assert.NotEqual("0|True", r.Lines[^1]);
            Assert.Matches(@"^\d\|(True|False)$", r.Lines[^1]);
        }
        finally
        {
            SharedPwshFixture.RestoreProcessWorkingDirectory(before);
            foreach (var f in folders) Directory.Delete(Path.Combine(dir, f));
            Directory.Delete(dir);
        }
    }

    [SkippableTheory]
    [Trait("Platform", "Windows")]
    [InlineData("C:/'Program Files'")]
    [InlineData("/c/'Program Files'")]
    [InlineData(@"C:/Program\ Files")]
    [InlineData(@"/c/Program\ Files")]
    [InlineData(@"C:\Program\ Files")]
    [InlineData("'C:\\Program Files'")]
    public void OnWindows_ADrivePathWithAQuotedPart_IsEntered(string word)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "no drives elsewhere");
        string before = Environment.CurrentDirectory;
        try
        {
            var r = CmdResult.Run(_fixture.AcquireFresh(), PsEmitter.Transpile("cd " + word + "; echo $?") + "; (Get-Location).ProviderPath");
            Assert.Equal(["0", @"C:\Program Files"], r.Lines);
        }
        finally { SharedPwshFixture.RestoreProcessWorkingDirectory(before); }
    }

    [Fact]
    public void ATargetThatIsThere_IsEntered()
    {
        string dir = Directory.CreateTempSubdirectory("psb-cd-").FullName, before = Environment.CurrentDirectory;
        Directory.CreateDirectory(Path.Combine(dir, "my dir"));
        try
        {
            var r = CmdResult.Run(_fixture.AcquireFresh(), PsEmitter.Transpile("cd '" + dir.Replace('\\', '/') + "'; cd my\\ dir; echo $?")
                + "; (Get-Location).ProviderPath");
            Assert.Equal(["0", Path.Combine(dir, "my dir")], r.Lines);
        }
        finally
        {
            SharedPwshFixture.RestoreProcessWorkingDirectory(before);
            Directory.Delete(Path.Combine(dir, "my dir"));
            Directory.Delete(dir);
        }
    }
}
