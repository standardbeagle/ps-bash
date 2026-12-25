using System.Collections;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary><see cref="BashShellState.Save"/> that throws.</summary>
public class BashShellStateFailedSaveTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public BashShellStateFailedSaveTests(SharedPwshFixture fixture) => _fixture = fixture;

    /// <summary>
    /// An alias table whose names cannot be read. Save lists them after it has copied the globals, so it throws with the
    /// history list and the ERR trap already in its hands, on every system and whatever the working directory is.
    /// </summary>
    public sealed class UnreadableAliases : Hashtable
    {
        public override ICollection Keys => throw new InvalidOperationException("alias names cannot be read");
    }

    [Fact]
    public void Save_ThatFails_LeavesTheHostsHistoryListAndTheErrTrapInPlace()
    {
        // No Restore follows a Save that threw, so nothing of the parent's may have been swapped by then.
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            "$host_ = [System.Collections.Generic.List[string]]::new(); $global:__BashHistoryList = $host_; "
            + "$trap = { 'err' }; $global:__BashTrapERR = $trap; $aliases = $global:BashUserAliases; "
            + "$why = 'nothing'; "
            + $"try {{ $global:BashUserAliases = [{typeof(UnreadableAliases).FullName}]::new(); "
            + "try { [void][PsBash.Cmdlets.BashShellState]::Save($ExecutionContext.SessionState) } "
            + "catch { $why = $_.Exception.GetBaseException().Message } } "
            + "finally { $global:BashUserAliases = $aliases }; "
            + "\"threw=$why; same=$([object]::ReferenceEquals($host_, $global:__BashHistoryList)) trap=$([object]::ReferenceEquals($trap, $global:__BashTrapERR))\"; "
            + "Remove-Variable -Scope Global __BashHistoryList, __BashTrapERR; $global:LASTEXITCODE = 0").AssertSuccess();

        Assert.Contains("threw=alias names cannot be read; same=True trap=True", r.Stdout);
    }
}
