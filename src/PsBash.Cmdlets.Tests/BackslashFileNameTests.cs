using System.Management.Automation;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Off Windows a <c>\</c> is an ordinary file-name character (docs/specs/paths.md), but PowerShell's FileSystem
/// provider folds it to <c>/</c>: a file literally named <c>a\b</c> was resolved as <c>a/b</c> by every cmdlet.
/// The fix is the choke point <see cref="ProviderPaths"/> (guard <c>ProviderPathChokePointGuardTests</c>); these pin
/// it through the cmdlets and the module helpers the emitter calls (<c>Test-BashPath</c>, <c>Get-BashTestItem</c>,
/// <c>Get-BashItem</c>). The bash side is the oracle <c>RuntimeCommandParityDifferentialTests.BackslashInAFileName_*</c>;
/// the direct-call glob half is ps-bash-only surface. On Windows <c>\</c> is a separator: these skip there.
/// </summary>
public class BackslashFileNameTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public BackslashFileNameTests(SharedPwshFixture fixture) => _fixture = fixture;

    private static string NewDir()
    {
        Skip.If(OperatingSystem.IsWindows(), "on Windows '\\' is a path separator");
        var dir = Path.Combine(Path.GetTempPath(), "ps-bash", "bslash-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a\\b"), "hi\n");
        return dir;
    }

    private CmdResult Run(string dir, string script) =>
        CmdResult.Run(_fixture.AcquireFresh(), $"Set-Location -LiteralPath '{dir}'; {script}");

    [SkippableTheory]
    [InlineData("Invoke-BashCat 'a\\b'", "hi")]
    [InlineData("Invoke-BashHead -n 1 'a\\b'", "hi")]
    [InlineData("Invoke-BashStat -c %n 'a\\b'", "a\\b")]
    [InlineData("Invoke-BashLs 'a\\b'", "a\\b")]
    [InlineData("Invoke-BashWc -c 'a\\b'", "3 a\\b")]
    [InlineData("Invoke-BashFind 'a\\b'", "a\\b")]
    [InlineData("Invoke-BashTest -f 'a\\b'; \"rc=$global:LASTEXITCODE\"", "rc=0")]
    [InlineData("Test-BashPath 'a\\b' -PathType Leaf", "True")]
    [InlineData("Test-BashPath 'a\\b' -PathType Container", "False")]
    [InlineData("Test-BashPath 'a\\b' -NonEmpty", "True")]
    [InlineData("Test-BashPath 'a\\c'", "False")]
    [InlineData("(Get-BashTestItem 'a\\b').Name", "a\\b")]
    [InlineData("$null -eq (Get-BashTestItem 'a\\c')", "True")]
    // A direct PowerShell call globs its own operand (no shell in front): the `\` in the pattern is literal.
    [InlineData("Invoke-BashLs '*\\*'", "a\\b")]
    [InlineData("Invoke-BashCat '?\\?'", "hi")]
    public void Reads_TheFileNamedWithABackslash(string script, string expected)
    {
        var dir = NewDir();
        try { Assert.Equal(expected, Run(dir, script).AssertSuccess().Stdout.Trim()); }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [SkippableFact]
    [Trait("Category", ChangesFiles.Category)]
    public void Mutators_ActOnTheNameAsWritten()
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        var dir = NewDir();
        try
        {
            Run(dir, "Invoke-BashCp 'a\\b' 'c\\d'; Invoke-BashMv 'c\\d' 'e\\f'; Invoke-BashTouch 'g\\h'; "
                + "Invoke-BashMkdir -p 'p\\q/r'; Invoke-BashRm 'g\\h'").AssertSuccess();
            Assert.Equal("hi\n", File.ReadAllText(Path.Combine(dir, "e\\f")));
            Assert.False(File.Exists(Path.Combine(dir, "c\\d")));
            Assert.False(File.Exists(Path.Combine(dir, "g\\h")));
            Assert.True(Directory.Exists(Path.Combine(dir, "p\\q", "r")));
            // Nothing was created under the folded spelling.
            Assert.False(Directory.Exists(Path.Combine(dir, "a")));
            Assert.False(Directory.Exists(Path.Combine(dir, "p", "q")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [SkippableFact]
    public void TheChokePoint_KeepsEveryOtherProviderRule()
    {
        var dir = NewDir();
        try
        {
            var pwsh = _fixture.AcquireFresh();
            pwsh.AddScript($"Set-Location -LiteralPath '{dir}'").Invoke();
            pwsh.Commands.Clear();
            var paths = ((EngineIntrinsics)pwsh.Runspace.SessionStateProxy.GetVariable("ExecutionContext")).SessionState;
            Assert.Equal(Path.Combine(dir, "a\\b"), ProviderPaths.Unresolved(paths, "a\\b"));
            Assert.Equal(Path.Combine(dir, "a\\b"), ProviderPaths.Unresolved(paths, "x/../a\\b"));   // `..` still folds
            Assert.Equal("/a\\b", ProviderPaths.Unresolved(paths, "/../a\\b"));                    // past the root
            Assert.Equal("\\lead", Path.GetFileName(ProviderPaths.Unresolved(paths, "\\lead")));    // never rooted by `\`
            Assert.Equal(Path.Combine(dir, "plain"), ProviderPaths.Unresolved(paths, "plain"));
            Assert.Equal(Path.Combine(dir, "a\\b"), Assert.Single(ProviderPaths.Resolved(paths, "a\\*")));
            Assert.Throws<ItemNotFoundException>(() => ProviderPaths.Resolved(paths, "z\\*"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
