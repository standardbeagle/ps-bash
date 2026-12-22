using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <c>$HOME</c> of a session is what was asked for, or the caller hears of it: never quietly somebody else's.
/// </summary>
public class ShellHomeTests
{
    // Whatever a folder may be called: the value is never read as code or split.
    public static TheoryData<string> Homes => new() { "/plain", "/a b", "/it's \"q\"", "/$HOME $(x) `y`", "/new\nline", "/*?[a]", "" };

    [Theory]
    [MemberData(nameof(Homes))]
    public void HandOver_SetsExactlyThatHome(string home)
    {
        using var rs = Open(InitialSessionState.CreateDefault());
        ShellHome.HandOver(rs, "/earlier");
        ShellHome.HandOver(rs, home);
        Assert.Equal(home, rs.SessionStateProxy.GetVariable("HOME"));
    }

    [Theory]
    [MemberData(nameof(Homes))]
    public void Restore_SetsExactlyThatHome(string home)
    {
        using var rs = Open(InitialSessionState.CreateDefault());
        ShellHome.HandOver(rs, "/subshell");
        InPipeline(rs, session => ShellHome.Restore(session, home));
        Assert.Equal(home, rs.SessionStateProxy.GetVariable("HOME"));
    }

    [Fact]
    public void AHomeThatCannotBeSet_IsAnError_NotTheOldHome()
    {
        using var rs = Open(InitialSessionState.CreateDefault());
        using (var ps = PowerShell.Create())
        {
            // Constant: not even -Force changes it.
            ps.Runspace = rs;
            ps.AddScript("Remove-Variable HOME -Scope Global -Force; New-Variable HOME /earlier -Option Constant,AllScope -Scope Global").Invoke();
            Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        }
        Assert.ThrowsAny<Exception>(() => ShellHome.HandOver(rs, "/mine"));
        Exception? seen = null;
        bool ran = false;
        InPipeline(rs, session => { ran = true; seen = Record.Exception(() => ShellHome.Restore(session, "/mine")); });
        Assert.True(ran);
        Assert.NotNull(seen);
        Assert.Equal("/earlier", rs.SessionStateProxy.GetVariable("HOME"));
    }

    private static Runspace Open(InitialSessionState state)
    {
        var rs = RunspaceFactory.CreateRunspace(state);
        rs.Open();
        return rs;
    }

    private static void InPipeline(Runspace rs, Action<SessionState> action)
    {
        using var ps = PowerShell.Create();
        ps.Runspace = rs;
        ps.AddScript("param($a) $a.Invoke($ExecutionContext.SessionState)").AddArgument(action).Invoke();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
    }
}
