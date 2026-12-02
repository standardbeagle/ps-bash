using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Tests for <c>Show-Styled</c> off a terminal. The xunit host always has redirected I/O, and the documented rule is
/// that a viewer of piped data never takes a terminal it does not have: like <c>less | cat</c>, it passes its input
/// through unchanged, so <c>... | Show-Styled | next</c> loses nothing. The interactive loop is covered by the PTY
/// tests (<c>ShowStyledPtyTests</c>). Oracle note (Directive 1): ps-bash-specific cmdlet surface.
/// </summary>
public class ShowStyledCommandTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public ShowStyledCommandTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public void NotATerminal_PassesEveryRowThrough()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var pwsh = _fixture.AcquireFresh();
        var script = """
            $rows = @(
              [pscustomobject]@{ PSTypeName='Process'; Name='chrome'; Id=1; class='busy' },
              [pscustomobject]@{ PSTypeName='Process'; Name='vim';    Id=2; class='idle' }
            )
            $rows | Show-Styled -Property Name,Id
            """;

        var result = pwsh.AddScript(script).Invoke();

        Assert.False(pwsh.HadErrors, string.Join("; ", pwsh.Streams.Error.Select(e => e.ToString())));
        Assert.Equal(new[] { "chrome", "vim" }, result.Select(r => r.Properties["Name"].Value?.ToString()));
    }

    [SkippableFact]
    public void NotATerminal_ThenNextStage_SeesTheSameObjects()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript("1..5 | Show-Styled | Measure-Object -Sum | ForEach-Object Sum").Invoke();

        Assert.False(pwsh.HadErrors, string.Join("; ", pwsh.Streams.Error.Select(e => e.ToString())));
        Assert.Equal("15", Assert.Single(result).ToString());
    }

    [SkippableFact]
    public void NoInput_ProducesNoOutput()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript("@() | Show-Styled").Invoke();

        Assert.False(pwsh.HadErrors, string.Join("; ", pwsh.Streams.Error.Select(e => e.ToString())));
        Assert.Empty(result);
    }
}
