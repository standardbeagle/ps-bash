using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <see cref="BashShellState.Save"/> that throws. Apart from <see cref="BashShellStateTests"/> because the test moves
/// the process working directory, which needs this collection.
/// </summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public class BashShellStateFailedSaveTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public BashShellStateFailedSaveTests(SharedPwshFixture fixture) => _fixture = fixture;

    [SkippableFact]
    public void Save_ThatFails_LeavesTheHostsHistoryListAndTheErrTrapInPlace()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows does not remove a directory a process is in");
        // No Restore follows a Save that threw, so nothing of the parent's may have been swapped by then.
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            "$was = [Environment]::CurrentDirectory; $d = [System.IO.Directory]::CreateTempSubdirectory('psbash-gone-').FullName; "
            + "$host_ = [System.Collections.Generic.List[string]]::new(); $global:__BashHistoryList = $host_; "
            + "$trap = { 'err' }; $global:__BashTrapERR = $trap; "
            + "$threw = $false; "
            + "try { [Environment]::CurrentDirectory = $d; [IO.Directory]::Delete($d); "
            + "try { [void][PsBash.Cmdlets.BashShellState]::Save($ExecutionContext.SessionState) } catch { $threw = $true } } "
            + "finally { [Environment]::CurrentDirectory = $was }; "
            + "\"threw=$threw same=$([object]::ReferenceEquals($host_, $global:__BashHistoryList)) trap=$([object]::ReferenceEquals($trap, $global:__BashTrapERR))\"; "
            + "Remove-Variable -Scope Global __BashHistoryList, __BashTrapERR; $global:LASTEXITCODE = 0").AssertSuccess();

        Assert.Contains("threw=True same=True trap=True", r.Stdout);
    }
}
