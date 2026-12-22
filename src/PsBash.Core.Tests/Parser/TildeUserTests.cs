using PsBash.Core.Parser;
using PsBash.Core.Platform;
using Xunit;

namespace PsBash.Core.Tests.Parser;

/// <summary>
/// <c>~user</c> is that user's home folder on Linux and macOS (bash: the user database), and stays text for a user that
/// does not exist and on Windows. Oracle (bash 5.2, Linux): <c>printf '%s\n' ~root ~root/x ~nosuch-user "~root" \~root</c>
/// prints /root, /root/x, ~nosuch-user, ~root, ~root. The home folder is asked of the system, not written here: root's is
/// /var/root on macOS. REGRESSION: <c>cp f ~bob</c> made a file called <c>~bob</c>.
/// </summary>
public class TildeUserTests
{
    private const string NoSuchUser = "nosuch-user-psb";

    [SkippableFact]
    public void HomeFolder_OfRoot_IsWhatTheSystemSays()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no user database to ask");
        Assert.True(AccountNames.TryHomeFolder("root", out var home));
        Assert.Equal(OperatingSystem.IsMacOS() ? "/var/root" : "/root", home);
        Assert.False(AccountNames.TryHomeFolder(NoSuchUser, out _));
        Assert.False(AccountNames.TryHomeFolder("", out _));
    }

    [SkippableTheory]
    [InlineData("echo ~root", "HOME")]
    [InlineData("echo ~root/x", "HOME/x")]
    [InlineData("x=~root:/a", "HOME")]
    [InlineData("for d in ~root/a; do echo $d; done", "HOME/a")]
    [InlineData("echo hi > ~root/nosuch-psb", "HOME/nosuch-psb")]
    public void AnExistingUser_IsItsHomeFolder(string script, string text)
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no user database to ask");
        Assert.True(AccountNames.TryHomeFolder("root", out var home));
        var ps = PsEmitter.Transpile(script)!;
        Assert.Contains(text.Replace("HOME", home), ps.Replace("'", ""));
        Assert.DoesNotContain("~root", ps);
    }

    [Theory]
    [InlineData("echo ~nosuch-user-psb", "~nosuch-user-psb")]
    [InlineData("echo ~nosuch-user-psb/x", "~nosuch-user-psb/x")]
    [InlineData("echo \"~root\"", "~root")]
    [InlineData("echo '~root'", "~root")]
    [InlineData("echo a~root", "a~root")]
    [InlineData("declare -A m=([k]=~root)", "~root")]   // bash 5.2 leaves a tilde there
    public void AnythingElse_StaysAsWritten(string script, string text)
        => Assert.Contains(text, PsEmitter.Transpile(script)!);

    [SkippableFact]
    public void OnWindows_ItStaysText()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");
        Assert.Contains("~root", PsEmitter.Transpile("echo ~root")!);
    }
}
