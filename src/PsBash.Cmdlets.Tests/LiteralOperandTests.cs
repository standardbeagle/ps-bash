using System.Management.Automation;
using System.Text.RegularExpressions;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// What a command makes of an operand. In transpiled bash the shell has expanded an unquoted <c>~</c> already, so a <c>~</c>
/// that arrives was quoted, and PowerShell's drives (<c>Temp:</c>, <c>Env:</c>) and providers (<c>FileSystem::</c>) are no
/// part of bash: the operand is a file name. A direct PowerShell call has no shell in front of it and keeps PowerShell's
/// reading. Every command resolves through <see cref="ProviderPaths"/>, <c>rm</c>, <c>mv</c> and <c>cp</c> included, so that
/// is compared, on text: no command here removes or moves anything. End to end, beside bash:
/// <c>Differential.Tests/QuotedPartsAreTextTests</c>.
/// </summary>
public class LiteralOperandTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public LiteralOperandTests(SharedPwshFixture fixture) => _fixture = fixture;

    private const string InBash = "$global:__BashOperandsExpanded = $true; ";

    /// <summary>The path an operand names, from a location that is the temp directory's own folder.</summary>
    private void WithSession(bool bash, Action<SessionState, string> test)
    {
        string dir = Directory.CreateTempSubdirectory("psb-literal-").FullName;
        try
        {
            var pwsh = _fixture.AcquireFresh();
            pwsh.AddScript($"Set-Location -LiteralPath '{dir}'; " + (bash ? InBash : "")).Invoke();
            var session = TestSession.Of(pwsh);
            try { test(session, dir); }
            finally
            {
                pwsh.AddScript("Remove-Variable -Scope Global __BashOperandsExpanded -ErrorAction Ignore").Invoke();
                pwsh.Commands.Clear();
            }
        }
        finally { Directory.Delete(dir); }
    }

    [Theory]
    [InlineData("~")]
    [InlineData("~/x")]
    [InlineData("~root")]
    [InlineData("a/~/b")]
    [InlineData("~a:b")]
    [InlineData("Temp:x")]
    [InlineData("Temp:/x")]
    [InlineData("Env:PATH")]
    [InlineData("Variable:")]
    [InlineData("FileSystem::f1")]
    [InlineData("Microsoft.PowerShell.Core/FileSystem::f1")]
    [InlineData("nodrive:x")]
    [InlineData("./Temp:x")]
    public void InTranspiledBash_AnOperandIsAFileName(string operand) => WithSession(bash: true, (session, dir) =>
        Assert.Equal((dir + "/" + operand.TrimStart('.', '/')).Replace('\\', '/'), ProviderPaths.Unresolved(session, operand).Replace('\\', '/')));

    [SkippableTheory]
    [InlineData(@"~\x")]
    [InlineData(@"Temp:\x")]
    [InlineData(@"FileSystem::a\b")]
    public void OffWindows_ABackslashAndATildeOrColon_AreAllCharacters(string operand)
    {
        Skip.If(OperatingSystem.IsWindows(), "a backslash separates folders on Windows");
        WithSession(bash: true, (session, dir) => Assert.Equal(dir + "/" + operand, ProviderPaths.Unresolved(session, operand)));
    }

    [Fact]
    public void AnAbsolutePathWithAColonOrATilde_IsKept() => WithSession(bash: true, (session, dir) =>
        Assert.Equal((dir + "/~/a:b").Replace('\\', '/'), ProviderPaths.Unresolved(session, dir + "/~/a:b").Replace('\\', '/')));

    [SkippableTheory]
    [Trait("Platform", "Windows")]
    [InlineData("C:/nosuch/x", @"C:\nosuch\x")]
    [InlineData(@"C:\nosuch\x", @"C:\nosuch\x")]
    [InlineData(@"\\server\share\x", @"\\server\share\x")]
    public void OnWindows_ADriveLetterAndAServer_StayWhatTheyAre(string operand, string expected)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "drive letters are Windows-only");
        WithSession(bash: true, (session, _) => Assert.Equal(expected, ProviderPaths.Unresolved(session, operand)));
    }

    [Theory]
    [InlineData("Temp:x", true, true)]
    [InlineData("Temp:x", false, true)]
    [InlineData("FileSystem::x", true, true)]
    [InlineData("C:/x", true, false)]
    [InlineData(@"C:\x", true, false)]
    [InlineData("C:x", true, false)]
    [InlineData("C:/x", false, true)]
    [InlineData(@"\\?\C:\x", true, false)]
    [InlineData("//?/C:/x", true, false)]
    [InlineData("plain", true, false)]
    public void NamesDrive_IsTheRuleOnBothKindsOfSystem(string path, bool windows, bool expected) =>
        Assert.Equal(expected, ProviderPaths.NamesDrive(path, windows));

    [Theory]
    [InlineData(@"C:\d\Temp:x", true, true)]
    [InlineData("Temp:x", true, true)]
    [InlineData("./a:b", true, true)]
    [InlineData("C:/d/f.txt:s", true, true)]
    [InlineData(@"\\?\C:\d\a:b", true, true)]
    [InlineData(@"\\server\share\a:b", true, true)]
    [InlineData(@"C:\d\x", true, false)]
    [InlineData("C:x", true, false)]
    [InlineData(@"\\?\C:\d\x", true, false)]
    [InlineData(@"\\server\share\x", true, false)]
    [InlineData("plain", true, false)]
    [InlineData("", true, false)]
    [InlineData("/d/Temp:x", false, false)]
    public void NamesStream_IsAColonAfterTheDrive(string path, bool windows, bool expected) =>
        Assert.Equal(expected, ProviderPaths.NamesStream(path, windows));

    /// <summary><c>echo x &gt; 'Temp:x'</c> left an empty file <c>Temp</c> with the text in a hidden stream, and status 0.</summary>
    [SkippableTheory]
    [InlineData("'x' | Invoke-BashRedirect -Path 'Temp:x'")]
    [InlineData("'x' | Invoke-BashTee 'Temp:x'")]
    [InlineData("Invoke-BashTouch 'Temp:x'")]
    [InlineData("Invoke-BashCp src 'Temp:x'")]
    [InlineData("Invoke-BashCp src './Temp:x'")]
    [InlineData("'x' | Invoke-BashSplit - 'Temp:x'")]
    public void OnWindows_AColonInANewName_IsRefused(string command)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "a colon in a name opens a stream on Windows only");
        string dir = Directory.CreateTempSubdirectory("psb-colon-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "src"), "x");
            var pwsh = _fixture.AcquireFresh();
            pwsh.AddScript($"Set-Location -LiteralPath '{dir}'; {InBash}{command} 2>&1 | Out-String; \"status $LASTEXITCODE\"");
            string output = string.Join("\n", pwsh.Invoke());
            pwsh.Commands.Clear();
            pwsh.AddScript("Remove-Variable -Scope Global __BashOperandsExpanded -ErrorAction Ignore; Set-Location -LiteralPath ([System.IO.Path]::GetTempPath())").Invoke();
            pwsh.Commands.Clear();

            Assert.Contains("cannot hold ':' on Windows", output);
            Assert.Contains("status 1", output);
            Assert.Equal(["src"], Directory.GetFileSystemEntries(dir).Select(Path.GetFileName));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>Decided, not left over: <c>Import-Module PsBash; Invoke-BashCat ~/x</c> reads the home directory.</summary>
    [Fact]
    public void ADirectCall_KeepsPowerShellsReading() => WithSession(bash: false, (session, _) =>
    {
        string home = session.Path.GetUnresolvedProviderPathFromPSPath("~");
        Assert.Equal(Path.Combine(home, "x"), ProviderPaths.Unresolved(session, "~/x"));
        Assert.Equal("f1", ProviderPaths.Unresolved(session, "FileSystem::f1"));
        Assert.Throws<System.Management.Automation.DriveNotFoundException>(() => ProviderPaths.Unresolved(session, "nodrive:x"));
    });

    /// <summary>A direct call reads what a drive of its own names; the same words in bash name no file.</summary>
    [Theory]
    [InlineData("Invoke-BashCat 'psbdrv:f'")]
    [InlineData("Invoke-BashHead 'psbdrv:f'")]
    [InlineData("Invoke-BashWc 'psbdrv:f'")]
    [InlineData("Invoke-BashGrep in 'psbdrv:f'")]
    [InlineData("Invoke-BashStat 'psbdrv:f'")]
    public void ADrive_IsForDirectCallsOnly(string command)
    {
        string dir = Directory.CreateTempSubdirectory("psb-literal-").FullName;
        string file = Path.Combine(dir, "f");
        File.WriteAllText(file, "in\n");
        try
        {
            string Script(string first) => $"Set-Location -LiteralPath '{dir}'; $null = New-PSDrive -Name psbdrv -PSProvider FileSystem -Root '{dir}' -Scope Global; {first}"
                + $"try {{ {command} }} finally {{ Remove-Variable -Scope Global __BashOperandsExpanded -ErrorAction Ignore; Remove-PSDrive psbdrv -Scope Global }}";
            CmdResult.Run(_fixture.AcquireFresh(), Script("")).AssertSuccess();
            Assert.Contains("No such file", CmdResult.Run(_fixture.AcquireFresh(), Script(InBash)).Stderr);
        }
        finally { File.Delete(file); Directory.Delete(dir); }
    }

    /// <summary>
    /// <c>rm</c>, <c>mv</c> and <c>cp</c> have no way of their own from an operand to a path: they use the resolver whose
    /// answers are above. Read from the source, so that nothing has to be removed to know it.
    /// </summary>
    [Theory]
    [InlineData("InvokeBashRmCommand.cs")]
    [InlineData("InvokeBashMvCommand.cs")]
    [InlineData("InvokeBashCpCommand.cs")]
    public void TheCommandsThatRemove_ResolveThroughTheSameFunction(string file)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ps-bash.sln"))) root = root.Parent;
        string source = Regex.Replace(File.ReadAllText(Path.Combine(root!.FullName, "src", "PsBash.Cmdlets", file)), @"//[^\n]*", "");

        Assert.Matches(@"FileSystemHelpers\.(ResolveOperands|ResolveOperandPaths|ProviderPath)\(", source);
        Assert.DoesNotMatch(@"FromPSPath|InvokeProvider|Resolve-Path|Get-Item|Convert-Path|\$HOME", source);
    }
}
