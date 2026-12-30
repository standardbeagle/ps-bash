using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Module-mode <c>cd</c> (<c>Invoke-BashCd</c>) must move BOTH halves of the working directory:
/// the PowerShell location and <see cref="Environment.CurrentDirectory"/>.
///
/// <para>The psm1 aliased <c>cd</c> straight to <c>Set-Location</c>, which moves only the first.
/// Under <c>Import-Module PsBash</c> in a plain pwsh that made every relative read through a .NET
/// path API resolve against the PRE-<c>cd</c> directory — a wrong file at exit 0, with no error
/// anywhere (see <c>LineStreamCatFileParityTests.Streamed_CatRelative_AfterModuleModeCdAlias_…</c>,
/// the end-to-end instance). These are the direct unit probes of the fix.</para>
///
/// <para>Oracle note (Directive 1): PowerShell-side working-directory state has no bash
/// equivalent to diff against — bash has one working directory, not two. Hand-written asserts.</para>
///
/// <para>Serialized with the other classes that move the process working directory (see
/// <see cref="ProcessWorkingDirectoryCollection"/>): it is per-process state, so two of them
/// running concurrently would corrupt each other.</para>
/// </summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public class InvokeBashCdCommandTests : IClassFixture<SharedPwshFixture>, IDisposable
{
    private readonly SharedPwshFixture _fixture;
    private readonly string _dir;
    private readonly string _sub;

    public InvokeBashCdCommandTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _dir = Path.Combine(Path.GetTempPath(), "psbash-cd-" + Guid.NewGuid().ToString("N"));
        _sub = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(_sub);
    }

    public void Dispose()
    {
        // `cd` leaves the process cwd inside the tree; Windows cannot delete the directory a
        // process is sitting in, so step out before removing it.
        SharedPwshFixture.RestoreProcessWorkingDirectory(Path.GetTempPath());
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void Cd_MovesBothHalvesOfTheWorkingDirectory()
    {
        // Seed BOTH halves inside the script: the fixture restores the process cwd right before
        // each invocation, so seeding from C# would be undone.
        var result = RunOneShot("cd 'sub'");

        AssertBothHalves(_sub, result);
    }

    [Fact]
    public void Cd_AliasResolvesToTheSyncingCommand_NotBareSetLocation()
    {
        // The whole fix is the alias target. If someone repoints it back at Set-Location the
        // behavior tests above still pass in isolation only by luck of ordering — this pins it.
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript("(Get-Alias cd).Definition").Invoke();

        Assert.Equal("Invoke-BashCd", result[0].ToString());
    }

    [Fact]
    public void Cd_Dash_ReturnsToThePreviousDirectory_BothHalves()
    {
        // `cd -` is Set-Location's own feature; splatting the operands through verbatim is what
        // keeps it working, and the sync must follow it back.
        var result = RunOneShot("cd 'sub'; cd -");

        AssertBothHalves(_dir, result);
    }

    [Fact]
    public void Cd_NoOperand_GoesHome_BothHalves()
    {
        var result = RunOneShot("cd");

        var home = result.Home;
        Assert.Equal(home, result.Location, ignoreCase: true);
        Assert.Equal(home, result.ProcessCwd, ignoreCase: true);
    }

    [Fact]
    public void Cd_MissingDirectory_FailsAndMovesNeitherHalf()
    {
        // A failed move must not sync: syncing on failure would be the same divergence with the
        // halves swapped.
        var result = RunOneShot("cd 'no-such-dir' -ErrorAction SilentlyContinue");

        AssertBothHalves(_dir, result);
    }

    /// <summary>
    /// Issue #30: a move that failed left <c>$LASTEXITCODE</c> at 0 and <c>$?</c> true, so <c>cd nope &amp;&amp; rm x</c>
    /// removed x in the folder before. bash: one diagnostic, status 1, no move.
    /// </summary>
    [Theory]
    [InlineData("cd 'no-such-dir'", "cd: no-such-dir: No such file or directory")]
    [InlineData("cd 'a-file'", "cd: a-file: Not a directory")]
    [InlineData("cd 'n*pe'", "cd: n*pe: No such file or directory")]
    [InlineData("cd 'NoDrive:x'", "cd: NoDrive:x: No such file or directory")]
    [InlineData("cd 'sub' 'other'", "cd: too many arguments")]
    // The caller's preference decides neither whether the move failed nor how it is reported.
    [InlineData("$ErrorActionPreference = 'SilentlyContinue'; cd 'no-such-dir'", "cd: no-such-dir: No such file or directory")]
    [InlineData("$ErrorActionPreference = 'Stop'; cd 'no-such-dir'", "cd: no-such-dir: No such file or directory")]
    public void Cd_FailedMove_ReportsOneErrorAndStatus1(string cd, string message)
    {
        File.WriteAllText(Path.Combine(_dir, "a-file"), "x");

        var (status, errors) = RunFailing(cd);

        Assert.Equal("1 False", status);
        Assert.Equal(message, Assert.Single(errors));
    }

    [Fact]
    public void Cd_FailedMove_ErrorActionSilentlyContinue_IsQuietButStillFails()
    {
        var (status, errors) = RunFailing("cd 'no-such-dir' -ErrorAction SilentlyContinue");

        Assert.Equal("1 False", status);
        Assert.Empty(errors);
    }

    [Fact]
    public void Cd_Dash_ToAFolderThatIsGone_NamesThatFolder()
    {
        var (status, errors) = RunFailing("cd 'sub'; cd ..; Remove-Item -LiteralPath 'sub'; cd -");

        Assert.Equal("1 False", status);
        var error = Assert.Single(errors);
        Assert.StartsWith("cd: ", error);
        Assert.EndsWith("sub: No such file or directory", error);
    }

    [Fact]
    public void Cd_AfterAFailedMove_ReportsSuccessAgain()
    {
        var result = RunOneShot("cd 'no-such-dir' 2>$null; cd 'sub'; if (-not $? -or $LASTEXITCODE -ne 0) { throw \"status $LASTEXITCODE\" }");

        AssertBothHalves(_sub, result);
    }

    /// <summary>Run a script whose last command is a <c>cd</c> that fails: <c>"$LASTEXITCODE $?"</c> right after it and
    /// what it wrote to the error stream. Neither half of the working directory may have moved.</summary>
    private (string Status, string[] Errors) RunFailing(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        var result = RunOneShot("$global:LASTEXITCODE = 0; " + script + "; $global:cdStatus = \"$LASTEXITCODE $?\"");
        var errors = pwsh.Streams.Error.Select(e => e.Exception.Message).ToArray();
        var status = pwsh.Runspace.SessionStateProxy.GetVariable("cdStatus")?.ToString() ?? "";
        AssertBothHalves(_dir, result);
        return (status, errors);
    }

    /// <summary>
    /// Run a script with both halves seeded at <see cref="_dir"/>, and report where both ended up.
    /// One invocation: the fixture resets between invocations, so a seed and the command that
    /// depends on it must not be split apart.
    /// </summary>
    private (string Location, string ProcessCwd, string Home) RunOneShot(string script)
    {
        var q = _dir.Replace("'", "''");
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript(
            $"[System.Environment]::CurrentDirectory = '{q}'; Set-Location -LiteralPath '{q}'; " +
            script + "; " +
            "$PWD.ProviderPath; [System.Environment]::CurrentDirectory; $HOME").Invoke();

        Assert.Equal(3, result.Count);
        return (Trim(result[0]), Trim(result[1]), Trim(result[2]));
    }

    private static string Trim(object value)
        => (value?.ToString() ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar);

    /// <summary>
    /// The process-cwd half is what getcwd(3) reports: the PHYSICAL path (macOS: /var/folders/... comes back
    /// as /private/var/folders/...). bash's `cd` is logical ($PWD keeps the typed path), so the PowerShell
    /// location half is allowed to be either spelling, but the process half is compared physically.
    /// </summary>
    private static void AssertBothHalves(string expected, (string Location, string ProcessCwd, string Home) actual)
    {
        Assert.True(
            string.Equals(expected, actual.Location, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Physical(expected), Physical(actual.Location), StringComparison.OrdinalIgnoreCase),
            $"location half: expected '{expected}', got '{actual.Location}'");
        Assert.Equal(Physical(expected), Physical(actual.ProcessCwd), ignoreCase: true);
    }

    private static string Physical(string path) => PsBash.Testing.PhysicalPath.Of(path);
}
