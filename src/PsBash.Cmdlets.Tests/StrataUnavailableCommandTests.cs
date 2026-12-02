using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <c>gtui</c> / <c>avtui</c> in a build without Strata (ps-bash-only surface, no GNU oracle): the alias resolves to a
/// stand-in that says the command is not in this build, exit 127. Regression: it failed with PowerShell's
/// "Invoke-BashGitTui: command not found". In a Strata build the real cmdlets exist, so these skip.
/// </summary>
public class StrataUnavailableCommandTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public StrataUnavailableCommandTests(SharedPwshFixture fixture) => _fixture = fixture;

    [SkippableTheory]
    [InlineData("Invoke-BashGitTui", "gtui")]
    [InlineData("Invoke-BashFfmpegTui", "avtui")]
    [InlineData("Invoke-BashFfmpegTui some/dir", "avtui")]
    public void WithoutStrata_SaysNotIncluded_Exit127(string script, string name)
    {
        Skip.If(StrataBuild.Enabled, "Strata is built in: the real TUI cmdlet runs.");
        CmdResult.Run(_fixture.AcquireFresh(), script)
            .AssertFailed(127, $"{name}: not included in this build (needs Strata; see ");
    }
}
